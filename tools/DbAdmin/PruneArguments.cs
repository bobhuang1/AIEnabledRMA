using AIEnabledRma.Domain.Operations;

namespace AIEnabledRma.Tools.DbAdmin;

/// <summary>
/// The flags of <c>DbAdmin prune</c>. A mistyped flag must not fall through to "no table named, so
/// all tables": with <c>--apply</c> that turns one table into the whole audit trail. <c>--check</c> is
/// the read-only form the daily host timer runs: it prints the dry-run report, records no sweep run,
/// and exits 3 when any table holds rows past its window; 1 stays for a usage or database error,
/// so the timer never tells an operator to apply a prune on a misconfigured host.
/// </summary>
public sealed record PruneArguments(bool Apply, bool Check, RetentionTargets Targets, string? Error)
{
    private static readonly Dictionary<string, RetentionTargets> Tables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["--mcp-calls"] = RetentionTargets.McpToolCalls,
        ["--operator-actions"] = RetentionTargets.OperatorActions,
        ["--review-items"] = RetentionTargets.ReviewItems,
        ["--webhook-events"] = RetentionTargets.WebhookEvents,
        ["--triage-refusals"] = RetentionTargets.TriageRefusals,
        ["--business-records"] = RetentionTargets.BusinessRecords,
        ["--notification-outbox"] = RetentionTargets.NotificationOutbox,
    };

    public static string TableFlagList => string.Join(", ", Tables.Keys);

    public static PruneArguments Parse(IEnumerable<string> arguments)
    {
        var apply = false;
        var check = false;
        var targets = RetentionTargets.None;

        foreach (var arg in arguments)
        {
            if (arg.Equals("--apply", StringComparison.OrdinalIgnoreCase))
            {
                apply = true;
                continue;
            }

            if (arg.Equals("--check", StringComparison.OrdinalIgnoreCase))
            {
                check = true;
                continue;
            }

            if (Tables.TryGetValue(arg, out var target))
            {
                targets |= target;
                continue;
            }

            return new PruneArguments(
                apply,
                check,
                targets,
                $"prune does not understand '{arg}'. Use --check, --apply and, optionally, "
                + $"{TableFlagList}; naming none prunes all {Tables.Count} tables.");
        }

        if (check && apply)
        {
            return new PruneArguments(
                apply,
                check,
                targets,
                "prune --check cannot be combined with --apply; the check never deletes.");
        }

        return new PruneArguments(apply, check, targets, null);
    }

    /// <summary>The exit code `--check` returns when it finds rows: distinct from 1, which means the
    /// check itself failed (bad flag, compose failure, database error).</summary>
    public const int RowsPastWindowExitCode = 3;

    public static int CheckExitCode(bool check, int totalRows) =>
        check && totalRows > 0 ? RowsPastWindowExitCode : 0;
}
