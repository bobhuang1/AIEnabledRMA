using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rules;

namespace AIEnabledRma.Tests;

/// <summary>
/// The retention windows are a decision, so they are pinned as data rather than left to whichever
/// constant the command happens to pass. A window widened or shortened here is a reviewable diff
/// with a number, not an edit buried in a query.
/// </summary>
public sealed class RetentionPolicyTests
{
    [Fact]
    public void The_shipped_windows_are_the_ones_that_were_chosen()
    {
        var policy = RetentionPolicy.Default;

        Assert.Equal(TimeSpan.FromDays(90), policy.McpToolCalls);
        Assert.Equal(TimeSpan.FromDays(730), policy.OperatorActions);
        Assert.Equal(TimeSpan.FromDays(90), policy.ResolvedReviewItems);
        Assert.Equal(TimeSpan.FromDays(90), policy.WebhookEvents);
        Assert.Equal(TimeSpan.FromDays(365), policy.TriageRefusals);
        Assert.Equal(TimeSpan.FromDays(2555), policy.BusinessRecords);
        Assert.Equal(TimeSpan.FromDays(90), policy.NotificationOutbox);
    }

    /// <summary>
    /// The operator trail is kept for the return window: a return that can still be disputed must
    /// still have the record of who moved it. If one of these two numbers moves without the other,
    /// the repository is keeping a decision and forgetting its justification.
    /// </summary>
    /// <remarks>
    /// A deployment that raises <c>RmaPolicy:ReturnWindowDays</c> moves the policy without moving
    /// this window, which is why the README says the two are equal at their defaults rather than
    /// that one is derived from the other. Deriving it would mean the prune command binds policy
    /// configuration, and a mistyped override would silently rewrite an audit window.
    /// </remarks>
    [Fact]
    public void The_operator_trail_is_kept_for_the_default_return_window()
    {
        Assert.Equal(new RmaPolicyOptions().ReturnWindowDays, RetentionPolicy.Default.OperatorActions.Days);
    }

    [Fact]
    public void Each_cutoff_is_its_own_window_before_now()
    {
        var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        var policy = new RetentionPolicy
        {
            McpToolCalls = TimeSpan.FromDays(10),
            OperatorActions = TimeSpan.FromDays(20),
            ResolvedReviewItems = TimeSpan.FromDays(30),
            WebhookEvents = TimeSpan.FromDays(40),
            TriageRefusals = TimeSpan.FromDays(50),
            BusinessRecords = TimeSpan.FromDays(60),
            NotificationOutbox = TimeSpan.FromDays(70),
        };

        Assert.Equal(now.AddDays(-10), policy.McpToolCallsBefore(now));
        Assert.Equal(now.AddDays(-20), policy.OperatorActionsBefore(now));
        Assert.Equal(now.AddDays(-30), policy.ResolvedReviewItemsBefore(now));
        Assert.Equal(now.AddDays(-40), policy.WebhookEventsBefore(now));
        Assert.Equal(now.AddDays(-50), policy.TriageRefusalsBefore(now));
        Assert.Equal(now.AddDays(-60), policy.BusinessRecordsBefore(now));
        Assert.Equal(now.AddDays(-70), policy.NotificationOutboxBefore(now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_window_that_is_not_positive_is_refused(int days)
    {
        var policy = new RetentionPolicy
        {
            McpToolCalls = TimeSpan.FromDays(90),
            OperatorActions = TimeSpan.FromDays(days),
            ResolvedReviewItems = TimeSpan.FromDays(90),
            WebhookEvents = TimeSpan.FromDays(90),
            TriageRefusals = TimeSpan.FromDays(365),
            BusinessRecords = TimeSpan.FromDays(2555),
            NotificationOutbox = TimeSpan.FromDays(90),
        };

        var refused = Assert.Throws<InvalidOperationException>(policy.EnsureUsable);

        // A zero window does not mean "keep nothing for now"; it means "delete the row just
        // written", which is the opposite of what the audit tables are for.
        Assert.Contains("positive", refused.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every window is a place the refusal happens, not only the operator trail the theory above sets:
    /// a comparison mutated from `&lt;=` to `&lt;` on any of the other four lets a zero window through, and the
    /// prune job then deletes the row it had just written.
    /// </summary>
    /// <remarks>
    /// That is what the shard's first measurement found: four survivors, one per window the refusal test
    /// never zeroed, all of them the same mutation. Pinning the refusal at each window is cheaper than
    /// pinning the message five times, and it is the property the job relies on.
    /// </remarks>
    [Theory]
    [InlineData(nameof(RetentionPolicy.McpToolCalls))]
    [InlineData(nameof(RetentionPolicy.OperatorActions))]
    [InlineData(nameof(RetentionPolicy.ResolvedReviewItems))]
    [InlineData(nameof(RetentionPolicy.WebhookEvents))]
    [InlineData(nameof(RetentionPolicy.TriageRefusals))]
    [InlineData(nameof(RetentionPolicy.BusinessRecords))]
    [InlineData(nameof(RetentionPolicy.NotificationOutbox))]
    public void Every_window_is_refused_when_it_is_zero_or_negative(string window)
    {
        static RetentionPolicy WithWindow(string window, TimeSpan span) => window switch
        {
            nameof(RetentionPolicy.McpToolCalls) => RetentionPolicy.Default with { McpToolCalls = span },
            nameof(RetentionPolicy.OperatorActions) => RetentionPolicy.Default with { OperatorActions = span },
            nameof(RetentionPolicy.ResolvedReviewItems) => RetentionPolicy.Default with { ResolvedReviewItems = span },
            nameof(RetentionPolicy.WebhookEvents) => RetentionPolicy.Default with { WebhookEvents = span },
            nameof(RetentionPolicy.TriageRefusals) => RetentionPolicy.Default with { TriageRefusals = span },
            nameof(RetentionPolicy.BusinessRecords) => RetentionPolicy.Default with { BusinessRecords = span },
            nameof(RetentionPolicy.NotificationOutbox) => RetentionPolicy.Default with { NotificationOutbox = span },
            _ => throw new ArgumentOutOfRangeException(nameof(window), window, "no such retention window"),
        };

        foreach (var span in new[] { TimeSpan.Zero, TimeSpan.FromDays(-1) })
        {
            // The policy is Default with one window replaced, so a refusal here can only be that window:
            // a policy that was unusable for some other reason would make the pin pass for the wrong one.
            var refused = Assert.Throws<InvalidOperationException>(WithWindow(window, span).EnsureUsable);

            Assert.Contains("positive", refused.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void All_is_every_table_and_no_more()
    {
        var everyTable = RetentionTargets.McpToolCalls
            | RetentionTargets.OperatorActions
            | RetentionTargets.ReviewItems
            | RetentionTargets.WebhookEvents
            | RetentionTargets.TriageRefusals
            | RetentionTargets.BusinessRecords
            | RetentionTargets.NotificationOutbox;

        Assert.Equal(RetentionTargets.All, everyTable);
        Assert.Equal(
            7,
            Enum.GetValues<RetentionTargets>()
                .Count(target => target is not RetentionTargets.None and not RetentionTargets.All));
    }
}
