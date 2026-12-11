namespace AIEnabledRma.Tests;

/// <summary>
/// The release rehearsal. These assertions are about the script's shape, not about Docker: what a
/// rollback can put back is proven by running <c>scripts/release-rehearsal.sh</c>, and what is
/// asserted here is that the script cannot quietly stop proving it. The failure that matters is a
/// rehearsal that keeps passing while it no longer deploys, no longer rolls back, or starts reaching
/// the stack the host is running.
/// </summary>
public sealed class ReleaseRehearsalScriptTests
{
    [Fact]
    public void The_rehearsal_uses_a_project_of_its_own()
    {
        var script = Script("release-rehearsal.sh");

        // The pack names itself aienabledrma-prod, and the whole rehearsal is safe only because the
        // project name is overridden. A script that deployed as the pack's own name would build over
        // a live deployment and then take its volumes down.
        Assert.Contains("PROJECT=rma-release-rehearsal", script, StringComparison.Ordinal);
        Assert.DoesNotContain("PROJECT=aienabledrma-prod", script, StringComparison.Ordinal);
        Assert.Contains("-p \"$PROJECT\"", script, StringComparison.Ordinal);

        // The deploy would otherwise take ports 80 and 443 from a host that is serving.
        Assert.Contains("ports: !override []", script, StringComparison.Ordinal);
        Assert.Contains("published: \"?(80|443)", script, StringComparison.Ordinal);

        // Before anything starts, the resolved project and the proxy's ports are checked: a wrapper
        // that stopped taking effect would otherwise be found by the deployment it broke.
        Assert.Contains("compose config", script, StringComparison.Ordinal);
        Assert.Contains("nothing was started", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_rehearsal_deploys_twice_and_rolls_back()
    {
        var script = Script("release-rehearsal.sh");

        // The deploy path and the rollback path themselves, not copies of them: a rehearsal that
        // ran its own `docker compose up` would stay green while the script an operator runs broke.
        Assert.Contains("./scripts/prod-release.sh", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/prod-rollback.sh", script, StringComparison.Ordinal);

        // The scripts read these; the rehearsal supplies a record and an env file of its own.
        Assert.Contains("RMA_RELEASES_FILE=", script, StringComparison.Ordinal);
        Assert.Contains("PROD_ENV_FILE=", script, StringComparison.Ordinal);

        // The second deploy is the event the rehearsal exists for, and the keep step is what makes
        // a rollback survive it.
        Assert.Contains("rma-keep", script, StringComparison.Ordinal);
        Assert.Contains("keep_running", script, StringComparison.Ordinal);

        // The record has to end up with four lines: two releases, and two rollbacks marked as such.
        Assert.Contains("rollback-of=", script, StringComparison.Ordinal);
        Assert.Contains("image_id", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_rehearsal_checks_what_a_rollback_promises()
    {
        var script = Script("release-rehearsal.sh");

        // Exit codes first: a rollback that fails is the whole finding.
        Assert.Contains("if ! rollback", script, StringComparison.Ordinal);

        // The images the earlier release named are still on the host.
        Assert.Contains("image inspect", script, StringComparison.Ordinal);

        // The pack comes back, serves, and a second rollback returns to the release it left.
        Assert.Contains("/health/ready", script, StringComparison.Ordinal);
        Assert.Contains("HTTP/1.1 200 OK", script, StringComparison.Ordinal);
        Assert.Contains("a second rollback returned to the release", script, StringComparison.Ordinal);

        // And a check that fails is a failed run: ok/FAIL lines, with the exit status following them.
        Assert.Contains("failures=$((failures + 1))", script, StringComparison.Ordinal);
        Assert.Contains("exit 1", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_rehearsal_leaves_nothing_behind()
    {
        var script = Script("release-rehearsal.sh");

        Assert.Contains("mktemp -d", script, StringComparison.Ordinal);
        Assert.Contains("trap cleanup EXIT", script, StringComparison.Ordinal);
        Assert.Contains("down -v --remove-orphans", script, StringComparison.Ordinal);

        // Root-owned files, as in the restore drill: a plain rm can fail, and an EXIT trap under
        // `set -e` would then report a rehearsal whose every check had passed as a failure.
        Assert.Contains("find /work -mindepth 1 -delete", script, StringComparison.Ordinal);
        Assert.Contains("rm -rf \"$WORK\" >/dev/null 2>&1 || true", script, StringComparison.Ordinal);

        // KEEP=1 is the one way to leave it behind, and it says so.
        Assert.Contains("KEEP", script, StringComparison.Ordinal);
        Assert.Contains("kept: project", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_gate_runs_the_rehearsal()
    {
        var workflow = RepositoryFile(".github/workflows/release-rehearsal.yml");

        Assert.Contains("run: ./scripts/release-rehearsal.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.Contains("pull_request:", workflow, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes: 30", workflow, StringComparison.Ordinal);
        Assert.Contains("contents: read", workflow, StringComparison.Ordinal);

        // It runs on a runner, so it needs nothing of a host: the script says what it needs, and no
        // credential is passed to it here.
        Assert.DoesNotContain("secrets.", workflow, StringComparison.Ordinal);
    }

    private static string Script(string name) => RepositoryFile($"scripts/{name}");

    private static string RepositoryFile(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), relativePath)).ReplaceLineEndings("\n");

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");
    }
}
