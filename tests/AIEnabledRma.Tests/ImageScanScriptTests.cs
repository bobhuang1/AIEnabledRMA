using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The NuGet audit fails on a vulnerable package and cannot see the images. This gate is the other
/// half, and what it proves depends entirely on the flags it passes: the images it builds, the
/// severity it fails on, the fix-only rule that keeps it usable, and the SBOM written even when the
/// scan fails. The scanner reads a tar rather than a socket, which is what lets the same script run
/// on the runner and on a workstation. The script and the job are asserted together because a job
/// that uploads a directory the script stopped writing would publish nothing and stay green.
/// </summary>
public sealed class ImageScanScriptTests
{
    private const string ScriptPath = "scripts/verify-image-scan.sh";

    [Fact]
    public void Every_shipped_image_is_scanned_and_gets_an_sbom()
    {
        var script = Script();

        foreach (var image in new[] { "web", "mcp", "rag", "dbadmin" })
        {
            Assert.Contains($"scan_image {image} ", script, StringComparison.Ordinal);
        }

        // The finding fails the run, and the SBOM is written after it: a run that fails still has
        // to leave behind what the image contains.
        Assert.Contains("--scanners vuln", script, StringComparison.Ordinal);
        Assert.Contains("--severity \"$SCAN_SEVERITY\"", script, StringComparison.Ordinal);
        Assert.Contains("--exit-code 1", script, StringComparison.Ordinal);
        Assert.Contains("--format cyclonedx", script, StringComparison.Ordinal);
        Assert.Contains("--output \"/sbom/$name.cdx.json\"", script, StringComparison.Ordinal);
        Assert.Contains("SCAN_SEVERITY=${SCAN_SEVERITY:-HIGH,CRITICAL}", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// An unfixed CVE in a base image cannot be closed by anything this repository does, so it fails
    /// no run and stays readable in the SBOM. Severity is the pair the NuGet audit uses for its own
    /// bar, so one gate is not stricter than the other without a reason written beside it.
    /// </summary>
    [Fact]
    public void Only_a_finding_with_a_published_fix_fails_the_run()
    {
        var script = Script();

        Assert.Contains("--ignore-unfixed", script, StringComparison.Ordinal);
        Assert.Contains("a published fix", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_scanner_is_pinned_by_digest()
    {
        var script = Script();

        // A tag names whatever was published most recently; the digest is the build this gate was
        // measured with, and the version is in the same value for a reader.
        var pinned = Regex.Match(
            script,
            @"aquasec/trivy:[0-9][^@\s]*@sha256:[0-9a-f]{64}",
            RegexOptions.CultureInvariant);

        Assert.True(pinned.Success, "the Trivy image is not pinned by tag and digest.");
        Assert.Contains("TRIVY_IMAGE=${TRIVY_IMAGE:-" + pinned.Value, script, StringComparison.Ordinal);

        // The daemon socket is spelled differently per platform; the tar is the same bytes on both.
        Assert.Contains("docker save -o", script, StringComparison.Ordinal);
        Assert.Contains("--input \"/scan/$name.tar\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_job_runs_the_script_and_publishes_the_sboms_even_on_a_failure()
    {
        var workflow = File
            .ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", "ci.yml"))
            .ReplaceLineEndings("\n");

        Assert.Contains("image-scan:", workflow, StringComparison.Ordinal);

        // The step runs the script, and replays its failures as annotations: a failing scan names its
        // finding inside a Trivy table, and that table is in a log that needs a token to read.
        Assert.Contains("./scripts/verify-image-scan.sh 2>&1 | tee image-scan.log", workflow, StringComparison.Ordinal);
        // The rows that matter, not every indented row of the table: `^ +` matched the whole of a
        // Trivy report and pushed the script's own FAIL lines past the cap.
        Assert.Contains("grep -E '^FAIL |CVE-[0-9]{4}-|GHSA-' image-scan.log", workflow, StringComparison.Ordinal);

        var upload = workflow.IndexOf("name: Publish the SBOMs", StringComparison.Ordinal);
        Assert.True(upload >= 0, "ci.yml no longer publishes the SBOMs.");

        var block = workflow[upload..];
        var nextJob = block.IndexOf("\n  restore-drill:", StringComparison.Ordinal);
        if (nextJob > 0)
        {
            block = block[..nextJob];
        }

        Assert.Contains("if: always()", block, StringComparison.Ordinal);
        Assert.Contains("path: artifacts/sbom/*.cdx.json", block, StringComparison.Ordinal);
        Assert.Contains("uses: actions/upload-artifact@", block, StringComparison.Ordinal);
    }

    /// <summary>
    /// The scan and the runtime-image job build the same Dockerfiles, so they share the layer cache;
    /// the scanner's database is cached in a host directory between runs. Caching is not allowed to
    /// soften the gate: the vulnerability flags stay as they are, and Trivy still refreshes its
    /// database before deciding whether the image passes.
    /// </summary>
    [Fact]
    public void The_scan_job_reuses_the_scanner_database_and_the_layer_cache()
    {
        var workflow = File
            .ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", "ci.yml"))
            .ReplaceLineEndings("\n");

        var start = workflow.IndexOf("  image-scan:", StringComparison.Ordinal);
        var end = workflow.IndexOf("  restore-drill:", StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "ci.yml no longer has the image-scan job between two jobs.");

        var job = workflow[start..end];

        Assert.Contains("RMA_IMAGE_CACHE: \"1\"", job, StringComparison.Ordinal);
        Assert.Contains(
            "TRIVY_CACHE_DIR: ${{ github.workspace }}/.trivy-cache",
            job,
            StringComparison.Ordinal);
        Assert.Contains(
            "uses: actions/cache@0057852bfaa89a56745cba8c7296529d2fc39830 # v4.3.0",
            job,
            StringComparison.Ordinal);
        Assert.Contains("path: .trivy-cache", job, StringComparison.Ordinal);
        // One cache entry per ISO week, computed in a step, so the history stays bounded instead of
        // growing by one entry for every run; old entries stop being read and expire.
        Assert.Contains("id: trivy-week", job, StringComparison.Ordinal);
        Assert.Contains("run: echo \"week=$(date -u +%G-W%V)\" >> \"$GITHUB_OUTPUT\"", job, StringComparison.Ordinal);
        Assert.Contains("key: trivy-db-${{ runner.os }}-${{ steps.trivy-week.outputs.week }}", job, StringComparison.Ordinal);
        Assert.DoesNotContain("key: trivy-db-${{ runner.os }}-${{ github.run_number }}", job, StringComparison.Ordinal);
        Assert.Contains("restore-keys:", job, StringComparison.Ordinal);
        Assert.Contains("if: steps.scope.outputs.documentation != 'true'", job, StringComparison.Ordinal);

        var script = Script();

        // A host directory is optional; without it the local gate keeps using the named volume.
        Assert.Contains("TRIVY_CACHE_VOLUME=${TRIVY_CACHE_VOLUME:-rma-trivy-cache}", script, StringComparison.Ordinal);
        Assert.Contains("if [ -n \"${TRIVY_CACHE_DIR:-}\" ]", script, StringComparison.Ordinal);
        Assert.Contains("cache=\"$(hostpath \"$TRIVY_CACHE_DIR\"):/root/.cache\"", script, StringComparison.Ordinal);
        Assert.Contains("cache=\"$TRIVY_CACHE_VOLUME:/root/.cache\"", script, StringComparison.Ordinal);

        // Buildx with the runtime images' own scopes, so the two jobs reuse each other's layers.
        Assert.Contains("buildx build --load", script, StringComparison.Ordinal);
        Assert.Contains("--cache-from \"type=gha,scope=$scope\"", script, StringComparison.Ordinal);
        Assert.Contains("--cache-to \"type=gha,mode=max,scope=$scope\"", script, StringComparison.Ordinal);
        Assert.Contains("scan_image web src/AIEnabledRma.Web/Dockerfile Web", script, StringComparison.Ordinal);
        Assert.Contains("scan_image mcp src/AIEnabledRma.Mcp/Dockerfile MCP", script, StringComparison.Ordinal);
        Assert.Contains("scan_image rag src/AIEnabledRma.Rag/Dockerfile RAG", script, StringComparison.Ordinal);
        Assert.Contains("scan_image dbadmin tools/DbAdmin/Dockerfile Ops", script, StringComparison.Ordinal);

        // The cached database lives in the workspace, which is the Docker build context: it has to be
        // excluded, or every build sends the database to the daemon and could copy it into a layer.
        var dockerignore = File
            .ReadAllText(Path.Combine(RepositoryRoot(), ".dockerignore"))
            .ReplaceLineEndings("\n");
        Assert.Contains(".trivy-cache/", dockerignore, StringComparison.Ordinal);

        // The failure rules are unchanged by the caching work.
        Assert.Contains("--ignore-unfixed", script, StringComparison.Ordinal);
        Assert.Contains("--severity \"$SCAN_SEVERITY\"", script, StringComparison.Ordinal);
        Assert.Contains("--exit-code 1", script, StringComparison.Ordinal);
    }

    private static string Script() =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), ScriptPath)).ReplaceLineEndings("\n");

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
