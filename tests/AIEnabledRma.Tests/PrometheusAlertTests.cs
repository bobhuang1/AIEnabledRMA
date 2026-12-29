using System.Text;
using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The scrape configuration and the alert rules are the only reader of the deployment's counters, so
/// they are also the only place where a renamed instrument, a label value that stopped being emitted,
/// a moved endpoint or a rotated header name turns into an alert that never fires — which reads
/// exactly like a deployment with nothing to report.
/// </summary>
/// <remarks>
/// Nothing here starts Prometheus. What is asserted is the pairing a running server cannot check for
/// a reader: every name these two files use exists in the source that defines it, so a rename in
/// <c>RmaMetrics</c>, <c>RagAdminGate</c> or the web host's endpoint list fails here instead of in an
/// incident that was never paged. The same shape as <see cref="OperationsRunbookTests"/>: read the
/// document, read the definition, require the two to agree.
/// </remarks>
public sealed class PrometheusAlertTests
{
    private const string ConfigPath = "deploy/prometheus/prometheus.yml.tmpl";
    private const string RulesPath = "deploy/prometheus/rules.yml";
    private const string RuleTestsPath = "deploy/prometheus/rules_test.yml";
    private const string MetricsSourcePath = "src/AIEnabledRma.Domain/Observability/RmaMetrics.cs";
    private const string GateSourcePath = "src/AIEnabledRma.Rag/RagAdminGate.cs";
    private const string WebSourcePath = "src/AIEnabledRma.Web/Program.cs";
    private const string RunbookPath = "docs/operations.md";

    /// <summary>
    /// Every counter the rules read is a name <c>MetricsSnapshot</c> actually writes: the instrument's
    /// name with its dots turned into underscores and a <c>_total</c> suffix, which is the exposition
    /// format's rule. A rule over a name nothing emits is a series that never appears, and Prometheus
    /// answers that with an empty result rather than an error, so the alert stays silent and so does
    /// everything that would have told an operator.
    /// </summary>
    [Fact]
    public void Every_counter_the_rules_read_is_one_the_host_writes()
    {
        var metrics = RepositoryFile(MetricsSourcePath);
        var named = Matches(Rules(), @"\brma_[a-z0-9_]+_total\b");

        Assert.NotEmpty(named);

        // The six counters, each by its own name, so a rules file that lost one is a failure
        // rather than a shorter list.
        foreach (var counter in new[]
                 {
                     "rma.triage.outcomes",
                     "rma.retrieval.fallbacks",
                     "rma.payments.failures",
                     "rma.notifications.failures",
                     "rma.rate_limit.fallbacks",
                     "rma.chat.refusals",
                 })
        {
            Assert.Contains($"\"{counter}\"", metrics, StringComparison.Ordinal);
            Assert.Contains(counter.Replace('.', '_') + "_total", named);
        }

        // The declared counters, mapped the way the exposition format names them: dots become
        // underscores and a counter gains `_total`. Underscores that are part of the instrument
        // name, as in `rma.rate_limit.fallbacks`, stay as they are.
        var declared = Regex.Matches(
                metrics,
                @"Meter\.CreateCounter<[^>]+>\(\s*""([^""]+)""",
                RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value.Replace('.', '_') + "_total")
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(declared);

        foreach (var name in named)
        {
            Assert.True(
                declared.Contains(name),
                $"{RulesPath} alerts on {name}, and no counter with that exposition name is declared in {MetricsSourcePath} (known: {string.Join(", ", declared)}).");
        }
    }

    /// <summary>
    /// The review-queue rule reads a gauge rather than a counter, so its name carries no
    /// <c>_total</c> suffix. The instrument has to exist in <c>RmaMetrics</c> and be declared as a
    /// gauge, because a rule over a name nothing emits stays silent for ever.
    /// </summary>
    [Fact]
    public void The_review_queue_rule_reads_the_gauge_the_host_declares()
    {
        var metrics = RepositoryFile(MetricsSourcePath);
        var rules = RepositoryFile(RulesPath);

        Assert.Contains("rma_review_queue_open > 10", rules, StringComparison.Ordinal);
        Assert.Contains("Gauge<long> ReviewQueueOpen", metrics, StringComparison.Ordinal);
        Assert.Contains("\"rma.review.queue.open\"", metrics, StringComparison.Ordinal);
    }

    [Fact]
    public void The_overdue_knowledge_review_rule_reads_the_gauge_the_host_declares()
    {
        var metrics = RepositoryFile(MetricsSourcePath);
        var rules = RepositoryFile(RulesPath);

        Assert.Contains("rma_knowledge_review_overdue > 0", rules, StringComparison.Ordinal);
        Assert.Contains("Gauge<long> KnowledgeReviewOverdue", metrics, StringComparison.Ordinal);
        Assert.Contains("\"rma.knowledge.review.overdue\"", metrics, StringComparison.Ordinal);
    }

    /// <summary>
    /// A selector value is a series: <c>outcome="failed"</c> matches nothing unless the host counts a
    /// failure under that exact string. The sets come from the source, so a renamed constant — the
    /// labels are the constants <c>RmaMetrics</c> declares — fails here instead of producing a rule
    /// that is valid YAML and permanently inactive.
    /// </summary>
    [Fact]
    public void Every_label_value_a_rule_selects_is_one_the_host_emits()
    {
        var metrics = RepositoryFile(MetricsSourcePath);
        var constants = ParseConstants(metrics);

        var emitted = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["outcome"] = ParseArray(metrics, "Outcomes", constants),
            ["reason"] =
            [
                .. ParseArray(metrics, "RetrievalFallbackReasons", constants),
                .. ParseArray(metrics, "ChatRefusalReasons", constants),
            ],
            // `stage` is shared by the payment counter and the notification counter.
            ["stage"] =
            [
                .. ParseArray(metrics, "PaymentStages", constants),
                .. ParseArray(metrics, "NotificationStages", constants),
            ],
        };

        Assert.All(emitted.Values, values => Assert.NotEmpty(values));

        var selected = Regex.Matches(
                Rules(),
                @"\b(outcome|reason|stage)=""([^""]+)""",
                RegexOptions.CultureInvariant)
            .Select(match => (Label: match.Groups[1].Value, Value: match.Groups[2].Value))
            .Distinct()
            .ToArray();

        Assert.NotEmpty(selected);

        foreach (var (label, value) in selected)
        {
            Assert.True(
                emitted[label].Contains(value, StringComparer.Ordinal),
                $"{RulesPath} selects {label}=\"{value}\", and {MetricsSourcePath} emits no such {label} "
                + $"(known: {string.Join(", ", emitted[label])}).");
        }

        // Each of the three labels is used, either as a selector or as the label a rule groups by: the
        // retrieval reason is alerted per reason (`sum by (reason)`), because every reason is a
        // fallback and the name of it is what says which one broke. A rules file that lost the
        // payment stage, the notification stage or the retrieval reason would still name a metric
        // and alert on all of it at once.
        var grouped = Regex.Matches(Rules(), @"\bby \(([^)]+)\)")
            .SelectMany(match => match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (var label in emitted.Keys)
        {
            Assert.True(
                selected.Any(entry => entry.Label == label) || grouped.Contains(label, StringComparer.Ordinal),
                $"{RulesPath} alerts on metrics that carry {label}, and neither selects nor groups by it.");
        }
    }

    /// <summary>
    /// The scrape target is the path the web host maps, read out of the host rather than repeated
    /// here: /metrics moved, or an operator's endpoint were scraped instead, and every rule above
    /// would be quiet for a reason none of them mention.
    /// </summary>
    [Fact]
    public void The_scrape_target_is_the_endpoint_the_web_host_maps()
    {
        var program = RepositoryFile(WebSourcePath);
        var mapped = Regex.Match(program, @"\.MapGet\(""(/metrics)""");

        Assert.True(mapped.Success, $"{WebSourcePath} no longer maps a /metrics endpoint.");

        var path = mapped.Groups[1].Value;
        var config = Normalize(Config());

        Assert.Contains($"metrics_path: {path}", config, StringComparison.Ordinal);

        // Over the name the proxy's certificate is issued for, not an address: a scrape by IP would
        // fail the certificate check on a deployment that is working.
        Assert.Contains("scheme: https", config, StringComparison.Ordinal);
        Assert.Contains("rma-web", config, StringComparison.Ordinal);

        // The target is a placeholder, not a committed host: the renderer fills it from RMA_WEB_HOST,
        // which is the name the proxy's certificate is issued for.
        Assert.Contains("- targets: - ${RMA_WEB_HOST}:443", config, StringComparison.Ordinal);
        Assert.DoesNotContain("returns.example.com", config, StringComparison.Ordinal);
        Assert.True(
            File.Exists(Path.Combine(RepositoryRoot(), "scripts", "render-prometheus-config.sh")),
            "the scrape configuration template has no renderer.");

        // The rules file it loads is the one in this directory, so an edit here is an edit that is
        // read: a rule_files entry pointing at a name nothing ships evaluates nothing.
        Assert.Contains($"rule_files:", config, StringComparison.Ordinal);
        Assert.Contains("/etc/prometheus/rules.yml", config, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(RepositoryRoot(), RulesPath)));
    }

    /// <summary>
    /// The header name is <c>RagAdminGate</c>'s, and the key it carries is a file. A literal in a
    /// configuration file that is committed publishes the operator key with the repository, which is
    /// the same fault the example env file's placeholder rule exists to stop, and it would open
    /// /metrics and the detail of /health to every reader of the checkout.
    /// </summary>
    [Fact]
    public void The_operator_key_is_the_gates_header_read_from_a_file()
    {
        var gate = RepositoryFile(GateSourcePath);
        var header = Regex.Match(gate, @"HeaderName = ""([^""]+)""").Groups[1].Value;

        Assert.False(string.IsNullOrEmpty(header), $"{GateSourcePath} no longer declares HeaderName.");

        var config = Normalize(Config());

        Assert.Contains($"{header}: files:", config, StringComparison.Ordinal);
        Assert.DoesNotContain($"{header}: \"", config, StringComparison.Ordinal);

        // The key is the web host's: docker-compose.prod.yml passes RMA_OPERATIONS_KEY to `web` as
        // Rag__Admin__ApiKey, and the RAG host's key guards a different set of endpoints.
        Assert.Contains("rma_operations_key", config, StringComparison.Ordinal);
        Assert.DoesNotContain("RMA_OPERATIONS_KEY=", config, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every rule has a duration, a severity and a next step. An alert with no <c>for:</c> pages on one
    /// scrape; one with no severity is routed by nothing; and one whose text does not name the
    /// runbook section sends the person holding the pager to the documentation index. The section it
    /// names has to exist in <c>docs/operations.md</c>, because a heading that was renamed leaves the
    /// annotation pointing at a section that is no longer there.
    /// </summary>
    [Fact]
    public void Every_rule_has_a_duration_a_severity_and_a_section_of_the_runbook()
    {
        var headings = Matches(RepositoryFile(RunbookPath), @"^## (.+)$");

        Assert.NotEmpty(headings);

        var alerts = Alerts();

        // One rule per counter, one for the model's own wait and one each for the review-queue,
        // overdue knowledge-review and two outbox gauges, so a rule that stops existing is a missing
        // alert and not a shorter file: triage, retrieval, payment, notification, rate-limit
        // fallback, slow provider, provider refusals, review backlog, overdue review, stuck outbox,
        // permanently failed message.
        Assert.Equal(11, alerts.Count);

        foreach (var (name, body) in alerts)
        {
            var text = Normalize(body);

            Assert.Matches(@"for: \d+[smhd]\b", text);
            Assert.Matches(@"severity: (critical|warning|info)", text);
            Assert.Contains("summary:", text, StringComparison.Ordinal);
            Assert.Contains("description:", text, StringComparison.Ordinal);
            Assert.Contains("docs/operations.md", text, StringComparison.Ordinal);

            Assert.True(
                headings.Any(heading => text.Contains(heading, StringComparison.Ordinal)),
                $"{RulesPath}'s {name} names no section that {RunbookPath} has; its headings are: "
                + $"{string.Join("; ", headings)}.");
        }
    }

    [Fact]
    public void The_outbox_rules_point_at_the_outbox_section_of_the_runbook()
    {
        var runbook = RepositoryFile(RunbookPath);
        var alerts = Alerts().ToDictionary(alert => alert.Item1, alert => Normalize(alert.Item2));

        Assert.Contains("## When the outbox is stuck or a message fails", runbook, StringComparison.Ordinal);

        foreach (var name in new[] { "RmaNotificationOutboxStuck", "RmaNotificationOutboxFailed" })
        {
            Assert.Contains("When the outbox is stuck or a message fails", alerts[name], StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A rule is gated only if something runs it. The unit test in <c>rules_test.yml</c> is where a
    /// rule that never fires is caught, and it names all three rules: a rule added here with no case
    /// there is a rule nobody proved can fire, which reads exactly like a rule with nothing to
    /// report. <c>scripts/verify-alerts.sh</c> runs it, and both the local gate and CI run the script.
    /// </summary>
    [Fact]
    public void Every_rule_has_a_case_in_the_unit_test()
    {
        var tests = RepositoryFile(RuleTestsPath);

        foreach (var (name, _) in Alerts())
        {
            Assert.Contains($"alertname: {name}", tests, StringComparison.Ordinal);
        }

        // Both directions: the file has to say a rule stays quiet as well as that it fires.
        Assert.Contains("exp_alerts: []", tests, StringComparison.Ordinal);
    }

    /// <summary>The alert name and body of each rule, in file order.</summary>
    private static List<(string Name, string Body)> Alerts()
    {
        var alerts = new List<(string, string)>();
        string? name = null;
        var body = new StringBuilder();

        foreach (var line in Rules().Split('\n'))
        {
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("- alert: ", StringComparison.Ordinal))
            {
                if (name is not null)
                {
                    alerts.Add((name, body.ToString()));
                }

                name = trimmed["- alert: ".Length..].Trim();
                body.Clear();
            }
            else if (name is not null)
            {
                body.Append(line).Append('\n');
            }
        }

        if (name is not null)
        {
            alerts.Add((name, body.ToString()));
        }

        return alerts;
    }

    /// <summary>
    /// The <c>public const string</c> declarations, by name: the label sets are written as those
    /// constants (<c>[Refused, Failed, ...]</c>), and reading the array's tokens without them would
    /// compare a selector against <c>Refused</c> rather than against <c>refused</c>.
    /// </summary>
    private static Dictionary<string, string> ParseConstants(string source)
    {
        var constants = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(source, @"public const string (\w+) = ""([^""]*)"";"))
        {
            constants[match.Groups[1].Value] = match.Groups[2].Value;
        }

        Assert.NotEmpty(constants);

        return constants;
    }

    /// <summary>
    /// One <c>string[]</c> from the source, its tokens resolved through the constants above and its
    /// bare literals unquoted.
    /// </summary>
    private static string[] ParseArray(string source, string name, Dictionary<string, string> constants)
    {
        var match = Regex.Match(
            source,
            @"string\[\] " + name + @" = \[(.*?)\];",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

        Assert.True(match.Success, $"{MetricsSourcePath} no longer declares {name}.");

        return match.Groups[1].Value
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(token => constants.TryGetValue(token, out var value) ? value : token.Trim('"'))
            .ToArray();
    }

    /// <summary>A YAML document with every run of whitespace collapsed, so a folded block or an indent matches a sentence.</summary>
    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private static string Config() => RepositoryFile(ConfigPath);

    private static string Rules() => RepositoryFile(RulesPath);

    private static string[] Matches(string text, string pattern) =>
        Regex.Matches(text, pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline)
            .Select(match => match.Groups.Count > 1 ? match.Groups[1].Value : match.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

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
