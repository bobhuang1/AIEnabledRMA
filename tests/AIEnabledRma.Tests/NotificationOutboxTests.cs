using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Web.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// The outbox against PostgreSQL: a message is stored before delivery, a duplicate key stores no
/// second row, a sent message is not sent again, failures back off and stop at the attempt limit,
/// and a failed message is listed for the operator.
/// </summary>
public sealed class NotificationOutboxTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    private readonly LiveDatabase _database = new("rma_notifications", MigrateTemplate);

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    private static Task MigrateTemplate(RmaDbContext db) =>
        db.Database.MigrateAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task Enqueue_stores_one_pending_message_before_sending_and_ignores_the_same_key_twice()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var notification = CustomerNotifications.Confirmed("jane@example.com", "Jane", "RMA-2026-00001");
        var key = CustomerNotifications.ConfirmedKey("RMA-2026-00001");
        var customerId = Guid.NewGuid();

        await using (var db = _database.CreateContext())
        {
            var outbox = new EfNotificationOutbox(db, new FakeClock(Now));

            Assert.True(await outbox.EnqueueAsync(notification, key, cancellationToken, customerId));
            Assert.False(await outbox.EnqueueAsync(notification, key, cancellationToken, customerId));
        }

        await using (var check = _database.CreateContext())
        {
            var row = Assert.Single(await check.NotificationOutbox.AsNoTracking().ToListAsync(cancellationToken));

            Assert.Equal(key, row.DedupeKey);
            Assert.Equal(customerId, row.CustomerId);
            Assert.Equal("jane@example.com", row.RecipientEmail);
            Assert.Equal("Jane", row.RecipientName);
            Assert.Equal(notification.Subject, row.Subject);
            Assert.Equal(notification.Body, row.Body);
            Assert.Equal(NotificationStatuses.Pending, row.Status);
            Assert.Equal(0, row.Attempts);
            Assert.Equal(Now, row.CreatedAtUtc);
            Assert.Equal(Now, row.NextAttemptAtUtc);
            Assert.Null(row.LastAttemptAtUtc);
            Assert.Null(row.SentAtUtc);
            Assert.Null(row.LastError);
        }
    }

    [Fact]
    public async Task A_pending_message_is_sent_once_and_marked_sent_without_a_second_send()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new FakeClock(Now);
        var notifier = new RecordingCustomerNotifier();
        var notification = CustomerNotifications.Confirmed("jane@example.com", "Jane", "RMA-2026-00002");
        var key = CustomerNotifications.ConfirmedKey("RMA-2026-00002");

        await using (var db = _database.CreateContext())
        {
            await new EfNotificationOutbox(db, clock).EnqueueAsync(notification, key, cancellationToken);
        }

        await using (var db = _database.CreateContext())
        {
            var processor = Processor(db, notifier, clock, new NotificationOutboxOptions());

            Assert.Equal(1, await processor.DeliverDueAsync(cancellationToken));
            Assert.Equal(0, await processor.DeliverDueAsync(cancellationToken));
        }

        Assert.Equal(1, notifier.Calls);
        var delivered = Assert.Single(notifier.Sent);
        Assert.Equal(notification.RecipientEmail, delivered.RecipientEmail);
        Assert.Equal(notification.RecipientName, delivered.RecipientName);
        Assert.Equal(notification.Subject, delivered.Subject);
        Assert.Equal(notification.Body, delivered.Body);

        await using (var check = _database.CreateContext())
        {
            var row = await check.NotificationOutbox.AsNoTracking().SingleAsync(
                message => message.DedupeKey == key,
                cancellationToken);

            Assert.Equal(NotificationStatuses.Sent, row.Status);
            Assert.Equal(1, row.Attempts);
            Assert.Equal(Now, row.LastAttemptAtUtc);
            Assert.Equal(Now, row.SentAtUtc);
            Assert.Null(row.LastError);
        }
    }

    [Fact]
    public async Task A_failed_message_retries_with_backoff_and_is_listed_for_the_operator_after_the_last_attempt()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new FakeClock(Now);
        var notifier = new RecordingCustomerNotifier { Failure = new InvalidOperationException("smtp down") };
        var options = new NotificationOutboxOptions
        {
            MaxAttempts = 3,
            RetryBaseDelaySeconds = 60,
            MaxRetryDelaySeconds = 3600,
        };
        var notification = CustomerNotifications.StatusChanged(
            "jane@example.com",
            "Jane",
            "RMA-2026-00003",
            AIEnabledRma.Domain.Rma.RmaRequestStatus.InRepair);
        var key = CustomerNotifications.StatusChangedKey("RMA-2026-00003", AIEnabledRma.Domain.Rma.RmaRequestStatus.InRepair);

        await using (var db = _database.CreateContext())
        {
            await new EfNotificationOutbox(db, clock).EnqueueAsync(notification, key, cancellationToken);
        }

        async Task<int> DeliverAsync()
        {
            await using var db = _database.CreateContext();
            return await Processor(db, notifier, clock, options).DeliverDueAsync(cancellationToken);
        }

        async Task<NotificationOutboxMessage> ReadAsync()
        {
            await using var db = _database.CreateContext();
            return await db.NotificationOutbox.AsNoTracking().SingleAsync(
                message => message.DedupeKey == key,
                cancellationToken);
        }

        Assert.Equal(0, await DeliverAsync());
        Assert.Equal(1, notifier.Calls);
        var first = await ReadAsync();
        Assert.Equal(NotificationStatuses.Pending, first.Status);
        Assert.Equal(1, first.Attempts);
        Assert.Equal(Now, first.LastAttemptAtUtc);
        Assert.Equal(Now.AddSeconds(60), first.NextAttemptAtUtc);
        Assert.Contains("InvalidOperationException: smtp down", first.LastError, StringComparison.Ordinal);
        Assert.Null(first.SentAtUtc);

        clock.UtcNow = Now.AddSeconds(59);
        Assert.Equal(0, await DeliverAsync());
        Assert.Equal(1, notifier.Calls);

        clock.UtcNow = Now.AddSeconds(60);
        Assert.Equal(0, await DeliverAsync());
        Assert.Equal(2, notifier.Calls);
        var second = await ReadAsync();
        Assert.Equal(NotificationStatuses.Pending, second.Status);
        Assert.Equal(2, second.Attempts);
        Assert.Equal(clock.UtcNow.AddSeconds(120), second.NextAttemptAtUtc);

        clock.UtcNow = Now.AddSeconds(180);
        Assert.Equal(0, await DeliverAsync());
        Assert.Equal(3, notifier.Calls);
        var third = await ReadAsync();
        Assert.Equal(NotificationStatuses.Failed, third.Status);
        Assert.Equal(3, third.Attempts);
        Assert.Equal(Now.AddSeconds(180), third.LastAttemptAtUtc);
        Assert.Null(third.SentAtUtc);

        clock.UtcNow = Now.AddHours(1);
        Assert.Equal(0, await DeliverAsync());
        Assert.Equal(3, notifier.Calls);
        Assert.Empty(notifier.Sent);

        await using (var db = _database.CreateContext())
        {
            var failed = await new EfOperationsRepository(db).FailedNotificationsAsync(10, cancellationToken);
            var row = Assert.Single(failed);
            Assert.Equal(key, row.DedupeKey);
            Assert.Contains("smtp down", row.LastError, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Outbox_health_counts_failed_messages_and_reports_the_oldest_pending_one()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using (var db = _database.CreateContext())
        {
            db.NotificationOutbox.AddRange(
                new NotificationOutboxMessage
                {
                    Id = Guid.NewGuid(),
                    DedupeKey = "health-pending-newer",
                    RecipientEmail = "jane@example.com",
                    RecipientName = "Jane",
                    Subject = "Newer",
                    Body = "Body",
                    CreatedAtUtc = Now.AddMinutes(5),
                    NextAttemptAtUtc = Now.AddMinutes(5),
                },
                new NotificationOutboxMessage
                {
                    Id = Guid.NewGuid(),
                    DedupeKey = "health-pending-oldest",
                    RecipientEmail = "jane@example.com",
                    RecipientName = "Jane",
                    Subject = "Oldest",
                    Body = "Body",
                    CreatedAtUtc = Now,
                    NextAttemptAtUtc = Now,
                },
                new NotificationOutboxMessage
                {
                    Id = Guid.NewGuid(),
                    DedupeKey = "health-failed",
                    RecipientEmail = "jane@example.com",
                    RecipientName = "Jane",
                    Subject = "Failed",
                    Body = "Body",
                    CreatedAtUtc = Now,
                    NextAttemptAtUtc = Now,
                    Status = NotificationStatuses.Failed,
                });
            await db.SaveChangesAsync(cancellationToken);
        }

        await using (var db = _database.CreateContext())
        {
            var health = await new EfOperationsRepository(db).NotificationOutboxHealthAsync(cancellationToken);

            Assert.Equal(1, health.Failed);
            Assert.Equal(Now, health.OldestPendingCreatedAtUtc);
        }
    }

    [Fact]
    public void Retry_delay_doubles_and_stops_at_the_cap()
    {
        var options = new NotificationOutboxOptions
        {
            RetryBaseDelaySeconds = 60,
            MaxRetryDelaySeconds = 300,
        };

        Assert.Equal(TimeSpan.FromSeconds(60), options.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(120), options.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(240), options.RetryDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(300), options.RetryDelay(4));
    }

    private static NotificationOutboxProcessor Processor(
        RmaDbContext db,
        ICustomerNotifier notifier,
        FakeClock clock,
        NotificationOutboxOptions options) =>
        new(
            db,
            notifier,
            clock,
            Options.Create(options),
            NullLogger<NotificationOutboxProcessor>.Instance);
}
