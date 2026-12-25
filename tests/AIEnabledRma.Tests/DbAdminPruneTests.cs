using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Tools.DbAdmin;

namespace AIEnabledRma.Tests;

/// <summary>
/// `prune --check` is the read-only question the daily host timer asks, and `--apply` stays an
/// operator decision. Its flags are parsed here the way the tool parses them, because a mistyped
/// flag that fell through to "no table named, so all six" would turn one table into the whole
/// audit trail the moment someone added --apply.
/// </summary>
public sealed class DbAdminPruneTests
{
    [Fact]
    public void No_flags_is_a_dry_run_over_all_tables_and_never_deletes()
    {
        var parsed = PruneArguments.Parse([]);

        Assert.Null(parsed.Error);
        Assert.False(parsed.Apply);
        Assert.False(parsed.Check);
        Assert.Equal(RetentionTargets.None, parsed.Targets);
    }

    [Fact]
    public void Check_and_table_flags_parse_in_any_order()
    {
        var parsed = PruneArguments.Parse(["--webhook-events", "--CHECK", "--review-items"]);

        Assert.Null(parsed.Error);
        Assert.True(parsed.Check);
        Assert.False(parsed.Apply);
        Assert.Equal(RetentionTargets.WebhookEvents | RetentionTargets.ReviewItems, parsed.Targets);
    }

    [Fact]
    public void Applying_a_named_table_stays_an_explicit_apply()
    {
        var parsed = PruneArguments.Parse(["--apply", "--business-records"]);

        Assert.Null(parsed.Error);
        Assert.True(parsed.Apply);
        Assert.False(parsed.Check);
        Assert.Equal(RetentionTargets.BusinessRecords, parsed.Targets);
    }

    [Fact]
    public void A_mistyped_flag_is_refused_before_it_can_prune_anything()
    {
        var parsed = PruneArguments.Parse(["--apply", "--mcp-call"]);

        Assert.NotNull(parsed.Error);
        Assert.Contains("does not understand '--mcp-call'", parsed.Error, StringComparison.Ordinal);
        Assert.Contains("--check", parsed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_refuses_apply_and_reports_rows_with_a_non_zero_exit()
    {
        var both = PruneArguments.Parse(["--check", "--apply"]);

        Assert.NotNull(both.Error);
        Assert.Contains("--check cannot be combined with --apply", both.Error, StringComparison.Ordinal);

        Assert.Equal(0, PruneArguments.CheckExitCode(check: true, totalRows: 0));
        Assert.Equal(1, PruneArguments.CheckExitCode(check: true, totalRows: 3));
        Assert.Equal(0, PruneArguments.CheckExitCode(check: false, totalRows: 3));
    }

    [Fact]
    public void The_tool_usage_names_the_check_flag()
    {
        var program = TestRepo.RepositoryText("tools", "DbAdmin", "Program.cs");

        Assert.Contains("prune [--check] [--apply]", program, StringComparison.Ordinal);
    }
}
