namespace AIEnabledRma.Tests;

/// <summary>
/// The three pins this repository keeps by hand now have an owner that watches them weekly: the
/// commit each action runs from, the versions in <c>Directory.Packages.props</c>, and the base
/// image digests in the Dockerfiles. The configuration is the whole feature, so it is asserted here
/// rather than trusted to survive the next edit: a deleted entry, a monthly interval or a directory
/// that no longer holds the Dockerfile all stop the updates without failing anything else.
/// </summary>
public sealed class DependabotConfigTests
{
    private const string ConfigPath = ".github/dependabot.yml";

    private static readonly string[] DockerDirectories =
    [
        "/src/AIEnabledRma.Web",
        "/src/AIEnabledRma.Mcp",
        "/src/AIEnabledRma.Rag",
        "/tools/DbAdmin",
    ];

    [Fact]
    public void All_three_pins_are_updated_every_week()
    {
        var config = File.ReadAllText(Path.Combine(RepositoryRoot(), ConfigPath));

        Assert.Contains("version: 2", config, StringComparison.Ordinal);

        // One block per ecosystem. The split keeps each entry's own settings together, so an
        // interval cannot be read from the wrong block.
        var blocks = config
            .Split("- package-ecosystem:", StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .ToArray();

        Assert.Equal(2 + DockerDirectories.Length, blocks.Length);

        var actions = Assert.Single(blocks, block => block.Contains("\"github-actions\"", StringComparison.Ordinal));
        var nuget = Assert.Single(blocks, block => block.Contains("\"nuget\"", StringComparison.Ordinal));
        var docker = blocks.Where(block => block.Contains("\"docker\"", StringComparison.Ordinal)).ToArray();

        Assert.Equal(DockerDirectories.Length, docker.Length);

        foreach (var block in new[] { actions, nuget })
        {
            Assert.Contains("directory: \"/\"", block, StringComparison.Ordinal);
            Assert.Contains("interval: \"weekly\"", block, StringComparison.Ordinal);
        }

        foreach (var directory in DockerDirectories)
        {
            var block = Assert.Single(
                docker,
                entry => entry.Contains($"directory: \"{directory}\"", StringComparison.Ordinal));
            Assert.Contains("interval: \"weekly\"", block, StringComparison.Ordinal);
            Assert.Contains("prefix: \"build\"", block, StringComparison.Ordinal);

            // Dependabot looks for a Dockerfile in the directory it is given; a directory that
            // stopped holding one would silently stop receiving base image updates.
            var dockerfile = Path.Combine(
                RepositoryRoot(),
                directory.TrimStart('/').Replace('/', Path.DirectorySeparatorChar),
                "Dockerfile");
            Assert.True(File.Exists(dockerfile), $"Dependabot watches {directory}, but it has no Dockerfile.");
        }
    }

    /// <summary>
    /// The pull request has to reach the gate, not only open: a path filter that ignored the
    /// configuration, the props file or a workflow would leave a dependabot pull request with no
    /// check to judge it, and a missing check reads as nothing to fix.
    /// </summary>
    [Fact]
    public void The_gate_runs_on_the_files_a_dependabot_pull_request_changes()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", "ci.yml"))
            .ReplaceLineEndings("\n");

        var start = workflow.IndexOf("  pull_request:", StringComparison.Ordinal);
        var end = workflow.IndexOf("  workflow_dispatch:", StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "ci.yml no longer has a pull_request trigger before workflow_dispatch.");

        var trigger = workflow[start..end];

        // No path filter at all: every pull request runs the gate, so the configuration, the props
        // file and the workflows Dependabot edits always reach it. The filter that ignored
        // documentation is gone because a skipped run leaves a required check absent rather than
        // green; `scripts/docs-only.sh` is what keeps a docs-only pull request cheap now.
        Assert.DoesNotContain("paths-ignore", trigger, StringComparison.Ordinal);
        Assert.DoesNotContain("paths:", trigger, StringComparison.Ordinal);

        // The restore that a stale lock file fails is the strict one: a bump that does not carry
        // its lock files is a red run, not a silent resolution.
        Assert.Contains("dotnet restore AIEnabledRma.slnx --locked-mode", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// The one step Dependabot cannot always finish is written down where an operator meets it:
    /// a package pull request whose downstream projects still carry the old lock file fails at
    /// restore with NU1004, and the README names that failure and the command that fixes it.
    /// </summary>
    [Fact]
    public void The_lock_file_step_a_package_update_can_need_is_documented()
    {
        var readme = File.ReadAllText(Path.Combine(RepositoryRoot(), "README.md"));

        Assert.Contains("## Dependency updates", readme, StringComparison.Ordinal);
        Assert.Contains(ConfigPath, readme, StringComparison.Ordinal);
        Assert.Contains("dotnet restore AIEnabledRma.slnx --force-evaluate", readme, StringComparison.Ordinal);
        Assert.Contains("NU1004", readme, StringComparison.Ordinal);
        Assert.Contains("Code security", readme, StringComparison.Ordinal);
    }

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
