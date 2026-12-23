using System.Globalization;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Rma;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Data;

public sealed class RmaRepository(RmaDbContext db) : IRmaRepository
{
    private readonly RmaDbContext _db = db;

    public async Task AddAsync(RmaRequest request, CancellationToken cancellationToken) =>
        await _db.RmaRequests.AddAsync(request, cancellationToken);

    public Task<RmaRequest?> GetByNumberAsync(string rmaNumber, CancellationToken cancellationToken) =>
        LoadQuery().FirstOrDefaultAsync(r => r.RmaNumber == rmaNumber, cancellationToken);

    public Task<RmaRequest?> GetByIdAsync(Guid id, CancellationToken cancellationToken) =>
        LoadQuery().FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task<IReadOnlyList<RmaRequest>> GetForCustomerAsync(
        Guid customerId,
        CancellationToken cancellationToken) =>
        await LoadQuery()
            .Where(r => r.CustomerId == customerId)
            .OrderByDescending(r => r.CreatedAtUtc)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The newest returns of a customer as summaries, projected and paged in SQL, and the total.
    /// </summary>
    public async Task<(IReadOnlyList<RmaRequestSummary> Page, int Total)> SummariesForCustomerAsync(
        Guid customerId,
        int take,
        CancellationToken cancellationToken)
    {
        var mine = _db.RmaRequests.AsNoTracking().Where(r => r.CustomerId == customerId);

        var page = await mine
            .OrderByDescending(r => r.CreatedAtUtc)
            .ThenBy(r => r.Id)
            .Take(take)
            .Select(r => new RmaRequestSummary(r.Id, r.RmaNumber, r.Status, r.Kind, r.CreatedAtUtc, r.Lines.Count))
            .ToListAsync(cancellationToken);

        return (page, await mine.CountAsync(cancellationToken));
    }

    /// <summary>
    /// Untracked on purpose: reconciliation reports on the row and files its own review item, so a
    /// tracked aggregate would invite a status write from a run that is only supposed to look.
    /// </summary>
    public async Task<IReadOnlyList<RmaRequest>> StalePaymentAuthorisationsAsync(
        DateTimeOffset unchangedSince,
        int take,
        CancellationToken cancellationToken) =>
        await _db.RmaRequests
            .AsNoTracking()
            .Where(r => r.PaymentTransactionId != null && r.UpdatedAtUtc <= unchangedSince)
            // A draft has no transaction yet; a rejected return never reached the payment step.
            .Where(r => r.Status != RmaRequestStatus.Draft && r.Status != RmaRequestStatus.Rejected)
            .OrderBy(r => r.UpdatedAtUtc)
            .Take(take)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<RmaRequest>> PaymentTransactionsAsync(
        int? take,
        CancellationToken cancellationToken)
    {
        var query = _db.RmaRequests
            .AsNoTracking()
            .Where(r => r.PaymentTransactionId != null)
            // A draft has no transaction yet; a rejected return never reached the payment step.
            .Where(r => r.Status != RmaRequestStatus.Draft && r.Status != RmaRequestStatus.Rejected)
            .OrderBy(r => r.UpdatedAtUtc)
            .ThenBy(r => r.Id);

        return take is { } bounded
            ? await query.Take(bounded).ToListAsync(cancellationToken)
            : await query.ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RmaRequest>> GetOpenForDeviceAsync(
        Guid deviceId,
        CancellationToken cancellationToken) =>
        await LoadQuery()
            .Where(r => r.Lines.Any(l => l.DeviceId == deviceId)
                        && r.Status != RmaRequestStatus.Cancelled
                        && r.Status != RmaRequestStatus.Closed
                        && r.Status != RmaRequestStatus.Rejected)
            .ToListAsync(cancellationToken);

    public async Task LockDevicesAsync(
        IReadOnlyList<Guid> deviceIds,
        CancellationToken cancellationToken)
    {
        // Sorted so two confirmations lock shared devices in the same order and cannot
        // deadlock each other. The locks release when the caller's transaction ends.
        foreach (var deviceId in deviceIds.Distinct().OrderBy(id => id))
        {
            await _db.Database
                .SqlQuery<Guid>($"SELECT id AS \"Value\" FROM devices WHERE id = {deviceId} FOR UPDATE")
                .ToListAsync(cancellationToken);
        }
    }

    public Task<bool> TryRunGuardedAsync(
        RmaRequest request,
        Func<Task> transition,
        CancellationToken cancellationToken)
    {
        // The context is registered with EnableRetryOnFailure, and EF refuses a user transaction
        // started outside the strategy that retries it. The transition sits inside this scope on
        // purpose: the lock only proves the row is unchanged while it is held, so the provider call
        // and the write that follows it have to land before the row is released.
        var strategy = _db.Database.CreateExecutionStrategy();

        return strategy.ExecuteAsync(async () =>
        {
            var seen = request.RowVersion;

            // The lock is taken first and released last. SELECT ... FOR UPDATE waits for a writer
            // already inside a transaction, then holds the row until this one ends, so the version
            // read under it is still true when the provider answers seconds later.
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

            // SqlQuery, not SqlQueryRaw: the id is a parameter here, and the build refuses raw SQL with
            // an interpolated value in it.
            var locked = await _db.Database
                .SqlQuery<int>($"SELECT 1 AS \"Value\" FROM rma_requests WHERE id = {request.Id} FOR UPDATE")
                .ToListAsync(cancellationToken);

            if (locked.Count == 0)
            {
                return false;
            }

            // Reload rather than trust the instance this context already tracks: it was read when the
            // operator's page was rendered, and only the stored row can say whether that is still what
            // is about to be charged.
            await _db.Entry(request).ReloadAsync(cancellationToken);

            if (request.RowVersion != seen)
            {
                return false;
            }

            await transition();

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        });
    }

    /// <summary>
    /// Allocates the next reference for the year from a database sequence, padded to five
    /// digits so the strings sort lexicographically in the same order they sort numerically.
    /// </summary>
    /// <remarks>
    /// The year is a naming convention only. The sequence is a single global counter, so
    /// numbering stays strictly increasing across a year boundary instead of restarting and
    /// colliding with a reference that was allocated on 31 December.
    /// </remarks>
    public async Task<string> NextRmaNumberAsync(DateOnly today, CancellationToken cancellationToken)
    {
        var prefix = string.Create(
            CultureInfo.InvariantCulture,
            $"RMA-{today.Year}-");

        // nextval is atomic and never repeats, so concurrent requests are safe by construction.
        // The old implementation read the highest stored number and added one, which returned
        // the same value to every request that raced between its read and its insert.
        var next = await _db.Database
            .SqlQueryRaw<int>("SELECT nextval('rma_number_seq') AS \"Value\"")
            .SingleAsync(cancellationToken);

        // The unique index on rma_number is the backstop for a number that is somehow already
        // present. Failing loudly beats issuing a duplicate reference to a second customer.
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}{next:D5}");
    }

    /// <remarks>
    /// Tracked, deliberately. A step loads the aggregate, changes it and commits, and EF Core then
    /// writes the columns that actually changed.
    /// <para>
    /// The alternative, which this used to do, was to hand out a no-tracking graph and have the
    /// workflow re-attach it with <c>Update()</c>. That marks every entity in the graph Modified, so
    /// an RMA step rewrote the customer, address, device and product rows beside it, and it failed
    /// outright with "another instance with the same key value is already being tracked" whenever
    /// the customer had been loaded through the customer repository earlier in the same request —
    /// which is exactly what picking a stored address on the shipping step does.
    /// </para>
    /// Lookups that only read a list (customer search) stay no-tracking; anything a step can
    /// change is loaded here.
    /// </remarks>
    private IQueryable<RmaRequest> LoadQuery() =>
        _db.RmaRequests
            .Include(r => r.Lines)
                .ThenInclude(l => l.Device)
                    .ThenInclude(d => d!.Product)
            // Warranties come with the device because the triage step re-runs the policy
            // against the recorded fault description. Without them every re-evaluation would
            // see an uncovered unit and turn a free return into a paid repair.
            .Include(r => r.Lines)
                .ThenInclude(l => l.Device)
                    .ThenInclude(d => d!.Warranties)
            .Include(r => r.Customer)
            .Include(r => r.ShipToAddress)
            .Include(r => r.Exclusions.OrderBy(e => e.SortOrder))
            .AsSplitQuery();
}
