using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Rma;

namespace AIEnabledRma.Tools.DbAdmin;

/// <summary>
/// The <c>prune</c> command, kept out of the top-level Program so a test can run it against a
/// database and prove its exit code and whether it wrote a sweep row.
/// </summary>
public static class PruneRunner
{
    public static async Task<int> RunAsync(
        RmaDbContext db,
        ISweepLedger sweeps,
        IClock clock,
        string[] args,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        var parsed = PruneArguments.Parse(args.Skip(1));
        if (parsed.Error is not null)
        {
            error.WriteLine(parsed.Error);
            return 1;
        }

        var apply = parsed.Apply;
        var check = parsed.Check;
        var targets = parsed.Targets;
        PruneReport report;

        try
        {
            report = await RetentionPruner.PruneAsync(
                db,
                RetentionPolicy.Default,
                clock.UtcNow,
                targets == RetentionTargets.None ? RetentionTargets.All : targets,
                apply,
                cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            if (!check)
            {
                await RecordAsync(sweeps, new SweepRun
                {
                    Id = Guid.NewGuid(),
                    Source = SweepSources.RetentionPrune,
                    AtUtc = clock.UtcNow,
                    Succeeded = false,
                    Detail = Truncate(failure.Message, 1000),
                }, error);
            }

            throw;
        }

        // --check is the timer's read-only question: no sweep row, so a check that finds rows is
        // not recorded as a prune, and the ledger keeps only operator runs.
        if (!check)
        {
            await RecordAsync(sweeps, new SweepRun
            {
                Id = Guid.NewGuid(),
                Source = SweepSources.RetentionPrune,
                AtUtc = clock.UtcNow,
                Succeeded = true,
                Checked = report.Tables.Count,
                Filed = report.TotalRows,
                Detail = apply ? "applied" : "dry run",
            }, error);
        }

        PrintPrune(report, output);

        var exitCode = PruneArguments.CheckExitCode(check, report.TotalRows);
        if (exitCode != 0)
        {
            error.WriteLine(
                $"retention check: {report.TotalRows} row(s) are past the retention window; review and run prune --apply.");
        }

        return exitCode;
    }

    private static void PrintPrune(PruneReport report, TextWriter output)
    {
        output.WriteLine(report.Applied
            ? "Retention applied:"
            : "Retention (dry run): nothing is deleted until you re-run with --apply.");

        foreach (var table in report.Tables)
        {
            // Some tables have a second rule the cutoff alone cannot say, and the operator reading
            // the report is the person who has to trust it.
            var scope = table.Target switch
            {
                RetentionTargets.ReviewItems => $"resolved at or before {table.Cutoff.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z (open items are never pruned)",
                RetentionTargets.BusinessRecords => $"updated at or before {table.Cutoff.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z (open returns are never pruned)",
                RetentionTargets.NotificationOutbox => $"not pending and created at or before {table.Cutoff.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z (pending messages are never pruned)",
                _ => $"at or before {table.Cutoff.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z",
            };

            output.WriteLine($"  {table.Table,-16} {scope}");
            output.WriteLine($"  {string.Empty,-16} {table.Rows} row(s) {(report.Applied ? "deleted" : "would be deleted")}");
        }

        output.WriteLine($"  total: {report.TotalRows} row(s) {(report.Applied ? "deleted" : "would be deleted")}.");
    }

    private static async Task RecordAsync(ISweepLedger sweeps, SweepRun run, TextWriter error)
    {
        try
        {
            await sweeps.RecordAsync(run, CancellationToken.None);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            error.WriteLine($"The run could not be recorded: {failure.Message}");
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
