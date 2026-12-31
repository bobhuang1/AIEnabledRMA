using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// A fired rule has to reach a person, and the three files that make that true are checked against
/// each other rather than trusted: the scrape configuration sends alerts somewhere, the Alertmanager
/// template gives them a receiver, and the gate that runs both is the one CI runs.
/// </summary>
/// <remarks>
/// The failure this file exists for is silent by construction. Prometheus accepts a configuration
/// with no <c>alerting:</c> block and evaluates the rules anyway; an Alertmanager accepts a
/// configuration whose receiver URL is empty and drops every message. Neither produces an error, and
/// both look exactly like a deployment with nothing to report, which is the same fault
/// <see cref="PrometheusAlertTests"/> catches one layer down.
/// </remarks>
public sealed class AlertRoutingTests
{
    private const string ConfigPath = "deploy/prometheus/prometheus.yml.tmpl";
    private const string RulesPath = "deploy/prometheus/rules.yml";
    private const string TemplatePath = "deploy/prometheus/alertmanager.yml.tmpl";
    private const string RendererPath = "scripts/render-alertmanager-config.sh";
    private const string GatePath = "scripts/verify-alerts.sh";
    private const string RunbookPath = "docs/operations.md";

    /// <summary>
    /// Prometheus has an Alertmanager to send to. Without the block the rules are evaluated and every
    /// result is kept for the graph only, which is the state this repository shipped in.
    /// </summary>
    [Fact]
    public void The_scrape_configuration_sends_its_alerts_somewhere()
    {
        var config = Normalize(RepositoryFile(ConfigPath));

        Assert.Contains("alerting:", config, StringComparison.Ordinal);
        Assert.Contains("alertmanagers:", config, StringComparison.Ordinal);

        // The target is a name and a port, in the same form the runbook's test alert uses: an address
        // here would pin one host's layout into a file every deployment reads.
        var target = Regex.Match(config, @"targets: - (\S+:\d+)");

        Assert.True(target.Success, $"{ConfigPath} has an alerting block with no target.");
        Assert.Equal("alertmanager:9093", target.Groups[1].Value);

        // And the runbook names the same endpoint, because that is where an operator sends the test
        // alert from. A runbook whose command names another port proves a path the deployment does
        // not use.
        Assert.Contains(target.Groups[1].Value, Normalize(RepositoryFile(RunbookPath)), StringComparison.Ordinal);
    }

    /// <summary>
    /// The template has a receiver for each severity the rules emit, and the command that fills in the
    /// address is the one the runbook gives.
    /// </summary>
    [Fact]
    public void The_template_gives_every_severity_a_receiver()
    {
        var template = Normalize(RepositoryFile(TemplatePath));

        // One placeholder, substituted by the renderer. A second one, or a literal URL, is an address
        // somebody pasted, which is the copy no deployment meant to keep.
        Assert.Single(Regex.Matches(template, Regex.Escape("${RMA_ALERT_WEBHOOK_URL}")));

        // The default route, and every route below it, names a receiver that exists: a route to a name
        // the `receivers:` list does not hold is a configuration Alertmanager refuses at startup.
        var declared = Regex.Matches(template, @"- name: (\w+)")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(declared);

        foreach (Match route in Regex.Matches(template, @"receiver: (\w+)"))
        {
            Assert.True(
                declared.Contains(route.Groups[1].Value),
                $"{TemplatePath} routes to '{route.Groups[1].Value}', which its receivers list does not hold.");
        }

        // Every severity the rules use is named by a route of its own, or falls to the default route
        // that names no matcher. The default route is the one before `routes:`, so its presence is
        // what keeps a severity added later from being dropped.
        var severities = Regex.Matches(Normalize(RepositoryFile(RulesPath)), @"severity: (\w+)")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(severities);

        var defaultRoute = template[..template.IndexOf("routes:", StringComparison.Ordinal)];

        Assert.Contains("receiver:", defaultRoute, StringComparison.Ordinal);

        foreach (var severity in severities)
        {
            Assert.True(
                template.Contains($"severity = \"{severity}\"", StringComparison.Ordinal)
                || defaultRoute.Contains("receiver:", StringComparison.Ordinal),
                $"{RulesPath} emits severity {severity}, and {TemplatePath} has no route for it.");
        }

        // A resolved message is the other half of the path: the person told the pack was failing has
        // to be told it recovered.
        Assert.Contains("send_resolved: true", template, StringComparison.Ordinal);
    }

    /// <summary>
    /// The gate that CI runs is the one that proves all of this, and the renderer is the only command
    /// that turns the template into a file: a gate that checks a hand-edited copy proves nothing about
    /// the template a deployment renders.
    /// </summary>
    [Fact]
    public void The_gate_renders_the_template_and_checks_it()
    {
        var gate = RepositoryFile(GatePath);

        Assert.Contains("render-alertmanager-config.sh", gate, StringComparison.Ordinal);
        Assert.Contains("check-config", gate, StringComparison.Ordinal);

        // The two refusals are the renderer's reason to exist, so the gate exercises both. A refusal
        // nobody runs is a refusal that can stop working.
        Assert.Contains("empty", gate, StringComparison.Ordinal);
        Assert.Contains("example", gate, StringComparison.Ordinal);

        // And the renderer refuses them rather than warning: an empty URL or a published example is a
        // file that drops every alert while looking configured.
        var renderer = RepositoryFile(RendererPath);

        Assert.Contains("RMA_ALERT_WEBHOOK_URL", renderer, StringComparison.Ordinal);
        Assert.Contains("alert-payload-lib.sh", renderer, StringComparison.Ordinal);
        Assert.Contains("alert_url_refusal_reason", renderer, StringComparison.Ordinal);
        Assert.DoesNotContain("alert_url_allowed", renderer, StringComparison.Ordinal);
        Assert.Contains("exit 1", renderer, StringComparison.Ordinal);

        // The example-host list has one owner, the shared alert library, and the renderer uses it
        // instead of keeping a second copy that can drift.
        var library = RepositoryFile("scripts/alert-payload-lib.sh");
        Assert.Contains("example.com", library, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", renderer, StringComparison.Ordinal);
    }

    /// <summary>
    /// A refusal prints the host and one reason, never the URL: a receiver URL can hold a token in
    /// its path, and a message that names the wrong rule sends the operator to the wrong fix.
    /// </summary>
    [Fact]
    public void The_renderer_prints_the_host_and_one_refusal_reason_but_not_the_url()
    {
        var directory = Directory.CreateTempSubdirectory("rma-render-refusals-");

        try
        {
            var output = Path.Combine(directory.FullName, "alertmanager.yml");
            var slashOutput = output.Replace('\\', '/');

            foreach (var (url, reason, host) in new[]
                     {
                         ("http://hooks.internal.corp/T000/secret-token", "not an https URL", "hooks.internal.corp"),
                         ("https://alerts.example.com/rma", "an example host", "alerts.example.com"),
                         ("https://replace-me.com/hook", "a placeholder host", "replace-me.com"),
                         ("https://alerts.rehearsal.invalid/rma", "a rehearsal host", "alerts.rehearsal.invalid"),
                         ("https:///path", "a URL with no host", string.Empty),
                     })
            {
                var (exit, _, error) = TestRepo.RunScript(
                    RendererPath,
                    [slashOutput],
                    new Dictionary<string, string> { ["RMA_ALERT_WEBHOOK_URL"] = url });

                Assert.Equal(1, exit);
                Assert.Contains(reason, error, StringComparison.Ordinal);
                if (host.Length > 0)
                {
                    Assert.Contains(host, error, StringComparison.Ordinal);
                }
                Assert.DoesNotContain(url, error, StringComparison.Ordinal);
                Assert.DoesNotContain("secret-token", error, StringComparison.Ordinal);
                Assert.False(File.Exists(output));
            }

            var (okExit, okOutput, okError) = TestRepo.RunScript(
                RendererPath,
                [slashOutput],
                new Dictionary<string, string>
                {
                    ["RMA_ALERT_WEBHOOK_URL"] = "https://alerts.rma-internal.net/rma",
                });
            Assert.True(okExit == 0, $"{okOutput}\n{okError}");
            Assert.True(File.Exists(output));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();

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
