using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The production pack is described in four places: the compose files, the example env file, the
/// operations runbook, and the startup checks in <c>ProductionConfiguration</c>. A setting renamed
/// or added in one place and forgotten in another fails at deployment, when the image is built and
/// the hosts refuse to start. This test compares the four descriptions so drift fails on the
/// change instead.
/// </summary>
public sealed class ProductionConfigDriftTests
{
    /// <summary>
    /// Variables the compose files substitute. Every one has to be named in the example env file,
    /// active or commented, so an operator copying it can see and fill the value.
    /// </summary>
    [Fact]
    public void Every_variable_the_production_compose_files_use_is_named_in_the_example_env()
    {
        var compose = ComposeText();
        var example = ExampleNamedVariables();

        // GIT_REVISION is resolved by scripts/prod-up.sh and passed to compose; it is deliberately
        // not stored in prod.env, because a copied commit sha outlives the checkout it names.
        var intentional = new HashSet<string>(StringComparer.Ordinal) { "GIT_REVISION" };

        var used = Regex.Matches(compose, @"\$\{([A-Z][A-Z0-9_]*)")
            .Select(match => match.Groups[1].Value)
            .Where(name => !intentional.Contains(name))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var missing = used.Where(name => !example.Contains(name)).ToArray();

        Assert.NotEmpty(used);
        Assert.True(
            missing.Length == 0,
            $"the production compose files use {string.Join(", ", missing)}, and deploy/prod.env.example does not name them.");
    }

    /// <summary>
    /// Every configuration key the Production startup checks read must be wired through compose,
    /// and any value compose takes for it must come from a variable the example names. A key the
    /// code refuses or reads but the pack never sets is a setting an operator cannot provide.
    /// </summary>
    [Fact]
    public void Every_setting_the_production_checks_read_is_wired_through_compose_and_the_example_env()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot(), "src", "AIEnabledRma.Domain", "Configuration", "ProductionConfiguration.cs"))
            .ReplaceLineEndings("\n");
        var compose = ComposeText();
        var example = ExampleNamedVariables();

        var keys = Regex.Matches(source, "\"([A-Za-z][A-Za-z0-9]*(?::[A-Za-z0-9]+)+)\"")
            .Select(match => match.Groups[1].Value)
            .Append("ConnectionStrings:Rma")
            .Append("AllowedHosts")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(keys);

        foreach (var key in keys)
        {
            var envKey = key.Replace(":", "__");
            var line = Regex.Match(
                compose,
                $@"(?m)^\s*{Regex.Escape(envKey)}:\s*(?<value>.+)$");

            Assert.True(
                line.Success,
                $"ProductionConfiguration reads {key}, and docker-compose.prod.yml never sets {envKey}.");

            foreach (Match variable in Regex.Matches(line.Groups["value"].Value, @"\$\{([A-Z][A-Z0-9_]*)"))
            {
                var name = variable.Groups[1].Value;
                Assert.True(
                    example.Contains(name),
                    $"{envKey} reads {name}, and deploy/prod.env.example does not name it.");
            }
        }
    }

    /// <summary>
    /// The trial preflight refuses a missing value before compose or a container starts. Every
    /// variable it requires has to be in the example env file, and the operations runbook has to
    /// tell the operator it is needed.
    /// </summary>
    [Fact]
    public void Every_value_the_trial_preflight_requires_is_in_the_example_env_and_the_runbook()
    {
        var preflight = File.ReadAllText(Path.Combine(RepositoryRoot(), "scripts", "trial-preflight.sh"))
            .ReplaceLineEndings("\n");
        var block = Regex.Match(preflight, @"for name in \\\s*\n(?<list>(?:[^\n]*\\\n)*[^\n]*); do");
        Assert.True(block.Success, "scripts/trial-preflight.sh no longer has the required-value loop.");

        var required = Regex.Matches(block.Groups["list"].Value, @"\b([A-Z][A-Z0-9_]{2,})\b")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(required);

        var example = ExampleNamedVariables();
        var runbook = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "operations.md"));

        var missingExample = required.Where(name => !example.Contains(name)).ToArray();
        var missingRunbook = required.Where(name => !Regex.IsMatch(runbook, $@"\b{Regex.Escape(name)}\b")).ToArray();

        Assert.True(
            missingExample.Length == 0,
            $"scripts/trial-preflight.sh requires {string.Join(", ", missingExample)}, and deploy/prod.env.example does not name them.");
        Assert.True(
            missingRunbook.Length == 0,
            $"scripts/trial-preflight.sh requires {string.Join(", ", missingRunbook)}, and docs/operations.md does not name them.");
    }

    private static string ComposeText()
    {
        var root = RepositoryRoot();
        return (File.ReadAllText(Path.Combine(root, "docker-compose.prod.yml"))
                + "\n"
                + File.ReadAllText(Path.Combine(root, "deploy", "compose.registry.yml")))
            .ReplaceLineEndings("\n");
    }

    private static HashSet<string> ExampleNamedVariables()
    {
        var example = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "prod.env.example"))
            .ReplaceLineEndings("\n");

        return Regex.Matches(example, @"(?m)^\s*#?\s*([A-Z][A-Z0-9_]*)=")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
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
