using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The runbook is only as good as the names it repeats: the script it tells an operator to run, the
/// setting it tells them to rotate, the service it tells them to stop, the endpoint it tells them to
/// curl, the file it tells them to read. Every one of those is defined somewhere else — a script
/// under <c>scripts/</c>, <c>docker-compose.prod.yml</c>, a host's <c>Program.cs</c> — and a rename
/// there leaves a document that reads perfectly and sends an operator to a command that does not
/// exist. These assertions read the names out of the runbook and require each one to be found in the
/// file that defines it. They also read the names back out of the pack: a service, or a required
/// secret, that the runbook never mentions is a step in the release that nobody documented.
/// </summary>
/// <remarks>
/// Nothing here starts a container or runs a deploy. The live proof stays with
/// <c>scripts/verify-compose.sh</c>, the restore drill and the checks in the runbook itself. What
/// these assertions add is the pairing a live run cannot check: that the words in the document are
/// the words in the repository.
/// </remarks>
public sealed class OperationsRunbookTests
{
    private const string RunbookPath = "docs/operations.md";
    private const string PackPath = "docker-compose.prod.yml";
    private const string ExamplePath = "deploy/prod.env.example";
    private const string RulesPath = "deploy/prometheus/rules.yml";

    /// <summary>
    /// The upper-case names the runbook sets for itself: an operator's own key value, the two
    /// values a rotation compares, the Git Bash switch that stops a container path being
    /// rewritten, and the browser `BrowserChatTests` reads when a machine keeps its browser
    /// somewhere unusual. They are not settings, so no file in the pack has to know them.
    /// </summary>
    private static readonly string[] RunbookLocals =
        ["OPERATOR_KEY", "NEW_KEY", "OLD_KEY", "MSYS_NO_PATHCONV", "RMA_BROWSER_PATH"];

    [Fact]
    public void Every_script_the_runbook_runs_is_a_script_that_ships()
    {
        var doc = Runbook();
        var named = Matches(doc, @"scripts/[a-z0-9-]+\.sh");

        // The five jobs of the runbook, each by its own script.
        foreach (var script in new[]
                 {
                     "scripts/verify-compose.sh",
                     "scripts/prod-release.sh",
                     "scripts/prod-rollback.sh",
                     "scripts/prod-up.sh",
                     "scripts/backup.sh",
                     "scripts/restore-drill.sh",
                     "scripts/with-age.sh",
                 })
        {
            Assert.Contains(script, named);
        }

        foreach (var script in named)
        {
            Assert.True(
                File.Exists(Path.Combine(RepositoryRoot(), script)),
                $"{RunbookPath} names {script}, which does not exist.");
        }
    }

    /// <summary>
    /// The paths the runbook repeats are the defaults the scripts resolve, not values a writer typed
    /// beside them. A record path that moved in the scripts, or a staging directory that changed,
    /// would leave the runbook telling an operator to look in a directory nothing writes to.
    /// </summary>
    [Fact]
    public void The_paths_the_runbook_names_are_the_defaults_the_scripts_use()
    {
        var doc = Runbook();

        var release = Script("scripts/prod-release.sh");
        var rollback = Script("scripts/prod-rollback.sh");
        var backup = Script("scripts/backup.sh");

        var record = Default(release, "RMA_RELEASES_FILE");

        Assert.Equal("deploy/releases.log", record);
        Assert.Equal(record, Default(rollback, "RMA_RELEASES_FILE"));
        Assert.Contains(record, doc, StringComparison.Ordinal);

        // The runbook tells an operator that the record is ignored by git, so it has to be.
        Assert.Contains(record, RepositoryFile(".gitignore"), StringComparison.Ordinal);

        var staging = Default(backup, "BACKUP_STAGING");

        Assert.Equal("/var/backups/aienabledrma", staging);
        Assert.Contains(staging, doc, StringComparison.Ordinal);
        Assert.Contains($"docker cp \"{staging}/$dump\"", doc, StringComparison.Ordinal);

        // Every other relative path the runbook sends a reader to exists, so a moved file shows up
        // here rather than as a dead link in an incident.
        foreach (var path in Matches(doc, @"deploy/[A-Za-z0-9._-]+"))
        {
            // Written by the first release, not shipped with the checkout.
            if (path == record)
            {
                continue;
            }

            // A directory as well as a file: the scrape configuration lives under deploy/prometheus/,
            // and the runbook names the directory rather than each file in it.
            var existing = Path.Combine(RepositoryRoot(), path);

            Assert.True(
                File.Exists(existing) || Directory.Exists(existing),
                $"{RunbookPath} names {path}, which is neither a file nor a directory.");
        }

        foreach (var path in Matches(doc, @"src/[A-Za-z0-9./*_-]+").Select(p => p.TrimEnd('*', '/')))
        {
            Assert.True(
                Directory.Exists(Path.Combine(RepositoryRoot(), path)),
                $"{RunbookPath} names {path}, which is not a directory.");
        }

        // The links in the runbook resolve from docs/.
        foreach (var link in Matches(doc, @"\]\(([a-z./-]+\.md)\)"))
        {
            Assert.True(
                File.Exists(Path.Combine(RepositoryRoot(), "docs", link)),
                $"{RunbookPath} links to {link}, which does not exist beside it.");
        }

        // The pack it says it follows is the pack that ships, read through the same file name a
        // command has to name.
        Assert.Contains("docker compose -f " + PackPath + " --env-file prod.env", doc, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(RepositoryRoot(), PackPath)));
        Assert.True(File.Exists(Path.Combine(RepositoryRoot(), ExamplePath)));
    }

    /// <summary>
    /// A setting the runbook asks an operator to rotate has to be one something reads. The names on
    /// the left are the document's; the names on the right are the pack's, the scripts' and the
    /// example env file's. A rename in any of those three leaves the runbook naming a value that is
    /// now read by nothing, and the rotation step silently does nothing.
    /// </summary>
    [Fact]
    public void Every_setting_the_runbook_rotates_is_one_the_pack_reads()
    {
        var doc = Runbook();
        var sources = Pack() + "\n" + RepositoryFile(ExamplePath) + "\n" +
                      string.Join("\n", Directory
                          .EnumerateFiles(Path.Combine(RepositoryRoot(), "scripts"), "*.sh")
                          .Order(StringComparer.Ordinal)
                          .Select(File.ReadAllText));

        var named = Matches(doc, @"\b[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+\b")
            .Where(name => !RunbookLocals.Contains(name, StringComparer.Ordinal))
            .ToArray();

        // The ones the rotation table is for. A document that lost either key would still name
        // plenty of settings, so the pair is asserted rather than the count.
        Assert.Contains("RMA_OPERATIONS_KEY", named);
        Assert.Contains("RAG_ADMIN_KEY", named);
        Assert.Contains("POSTGRES_PASSWORD", named);

        foreach (var name in named)
        {
            Assert.True(
                Regex.IsMatch(sources, $@"\b{name}\b"),
                $"{RunbookPath} names {name}, and no script, compose file or example env file reads it.");
        }
    }

    /// <summary>
    /// The other direction, for the values that are secrets: a required secret the pack gains and the
    /// runbook never names is a rotation the operator will not perform, on the release that needs it.
    /// </summary>
    [Fact]
    public void Every_required_secret_the_pack_takes_is_a_rotation_the_runbook_names()
    {
        var doc = Runbook();
        var required = Matches(Pack(), @"\$\{([A-Z][A-Z0-9_]+):\?set");

        var secrets = required
            .Where(name => name.Contains("KEY", StringComparison.Ordinal)
                || name.Contains("SECRET", StringComparison.Ordinal)
                || name.Contains("PASSWORD", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(secrets);

        foreach (var secret in secrets)
        {
            Assert.True(
                doc.Contains(secret, StringComparison.Ordinal),
                $"{PackPath} requires {secret}, and {RunbookPath} has no rotation step for it.");
        }

        // The runbook's claim that the two operational keys are different settings, read by different
        // hosts: the web host's key is RMA_OPERATIONS_KEY and the RAG host's is RAG_ADMIN_KEY.
        Assert.Contains("${RMA_OPERATIONS_KEY:", ServiceBlock("web"), StringComparison.Ordinal);
        Assert.DoesNotContain("${RAG_ADMIN_KEY:", ServiceBlock("web"), StringComparison.Ordinal);
        Assert.Contains("${RAG_ADMIN_KEY:", ServiceBlock("rag"), StringComparison.Ordinal);
        Assert.DoesNotContain("${RMA_OPERATIONS_KEY:", ServiceBlock("rag"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Every service the runbook starts, stops, execs, reads or sweeps is a service the pack defines.
    /// The names are read out of the commands the document shows, not out of a list in this file, so
    /// a rename in the pack fails here instead of in an incident.
    /// </summary>
    [Fact]
    public void Every_service_the_runbook_commands_is_a_service_the_pack_defines()
    {
        var doc = Runbook();
        var services = Services();

        // One service after the verb, including the `ps -q` inside a `docker cp` command and the
        // `exec -T` that feeds a restore.
        var one = Matches(
            doc,
            @"\$(?:\{COMPOSE\}|COMPOSE)[ \t]+(?:ps -q|ps|logs|exec -T|exec|up -d --force-recreate|run --rm)[ \t]+([a-z][a-z0-9-]*)");

        Assert.NotEmpty(one);

        // Several services after the verb: what a restore stops, and what it starts again.
        var many = Matches(doc, @"\$(?:\{COMPOSE\}|COMPOSE)\s+stop\s+([a-z][a-z0-9 -]*)$")
            .Concat(Matches(doc, @"scripts/prod-up\.sh\s+up -d --no-build\s+([a-z][a-z0-9 -]*)$"))
            .SelectMany(names => names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(many);

        foreach (var name in one.Concat(many))
        {
            Assert.True(
                services.ContainsKey(name),
                $"{RunbookPath} commands the service {name}, and {PackPath} does not define it.");
        }

        // The set the runbook uses covers the deploy path, the proxy, the database and the sweep.
        foreach (var name in new[] { "web", "mcp", "postgres", "proxy", "rag", "reconcile-payments" })
        {
            Assert.Contains(name, one.Concat(many));
        }

        // And every service a plain `up` starts is named, because that is the list an operator
        // compares `$COMPOSE ps` against. The one behind the ops profile is not in it.
        var started = services
            .Where(service => !service.Value.Contains("profiles:", StringComparison.Ordinal))
            .Select(service => service.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var line = doc.Split('\n').First(l => l.Contains("shows `", StringComparison.Ordinal));
        var shown = Matches(
            line[line.IndexOf("shows `", StringComparison.Ordinal)..line.IndexOf('.', line.IndexOf("shows `", StringComparison.Ordinal))],
            "`([a-z][a-z0-9-]*)`")
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(started, shown);
    }

    /// <summary>
    /// The verbs the runbook runs through the one-shot service are verbs the tool accepts. A sweep
    /// the document spells differently from the tool's own usage line is a command that exits with
    /// a usage error in the middle of a restore.
    /// </summary>
    [Fact]
    public void The_admin_verbs_the_runbook_runs_are_verbs_the_tool_accepts()
    {
        var doc = Runbook();
        var program = Script("tools/DbAdmin/Program.cs");
        // The argument list itself holds angle brackets (`--file <json>`), so the capture runs to the
        // last one rather than to the first.
        var usage = Regex.Match(program, @"Console\.WriteLine\(""Usage: DbAdmin <(.+)>""\)");

        Assert.True(usage.Success, "tools/DbAdmin/Program.cs no longer prints a usage line.");

        var accepted = usage.Groups[1].Value;

        foreach (var command in Matches(doc, @"\$(?:\{COMPOSE\}|COMPOSE)\s+run --rm [a-z][a-z0-9-]*\s+([^#\n]+)"))
        {
            foreach (var word in command.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                // A number is an argument value, not a verb: `--older-than 24`.
                if (Regex.IsMatch(word, @"^[a-z-]+$"))
                {
                    Assert.True(
                        accepted.Contains(word, StringComparison.Ordinal),
                        $"{RunbookPath} runs `{command.Trim()}`, and DbAdmin does not accept {word}.");
                }
            }
        }
    }

    /// <summary>
    /// Every endpoint the runbook curls is an endpoint a host maps, and the header it sends is the
    /// one the gate reads. These are the checks an operator runs first, so a path that moved in a
    /// host's <c>Program.cs</c> leaves the "is it healthy" step answering 404 to the one person who
    /// needs an answer.
    /// </summary>
    [Fact]
    public void Every_endpoint_the_runbook_checks_is_one_a_host_maps()
    {
        var doc = Runbook();

        var mapped = Matches(RepositoryFile("src/AIEnabledRma.Web/Program.cs"), @"\.Map(?:Get|Post)\(""(/[a-z/-]+)""")
            .Concat(Matches(RepositoryFile("src/AIEnabledRma.Rag/Program.cs"), @"\.Map(?:Get|Post)\(""(/[a-z/-]+)"""))
            .Concat(Matches(RepositoryFile("src/AIEnabledRma.Mcp/McpHttpOptions.cs"), @"Path \{ get; set; \} = ""(/[a-z/-]+)"""))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var documented = Matches(
            doc,
            @"(/(?:health/ready|health|metrics|diagnostics|retrieve|rag/reload|mcp))\b");

        foreach (var path in new[]
                 {
                     "/health",
                     "/health/ready",
                     "/metrics",
                     "/diagnostics",
                     "/retrieve",
                     "/rag/reload",
                     "/mcp",
                 })
        {
            Assert.Contains(path, documented);
        }

        foreach (var path in documented)
        {
            Assert.True(
                mapped.Contains(path, StringComparer.Ordinal),
                $"{RunbookPath} calls {path}, and no host maps it.");
        }

        // The tool server's path is the one its own options default to, because that is what the
        // runbook's URL has to name: https://$RMA_MCP_HOST/mcp.
        Assert.Contains("app.MapMcp(http.Path)", RepositoryFile("src/AIEnabledRma.Mcp/McpHttpHost.cs"), StringComparison.Ordinal);
        Assert.Contains("POST \"https://$RMA_MCP_HOST/mcp\"", doc, StringComparison.Ordinal);

        // One header carries both operational keys, sent to curl on stdin so the key never reaches
        // the command line, and the runbook sends no other X- header.
        var header = Regex.Match(
            RepositoryFile("src/AIEnabledRma.Rag/RagAdminGate.cs"),
            @"HeaderName = ""([^""]+)""").Groups[1].Value;

        Assert.Equal("X-Rag-Admin-Key", header);
        Assert.Contains($"printf '{header}: %s\\n'", doc, StringComparison.Ordinal);

        var sentHeaders = Matches(doc, @"printf '([A-Za-z0-9-]+): %s")
            .Concat(Matches(doc, @"-H [""']([A-Za-z0-9-]+):"));
        foreach (var sent in sentHeaders.Where(name => name.StartsWith("X-", StringComparison.Ordinal)))
        {
            Assert.Equal(header, sent);
        }
    }

    /// <summary>
    /// The runbook says how many alerts <c>rules.yml</c> carries, in the sentence that names the
    /// file. The number is the file's, not a writer's memory: a rule deleted from <c>rules.yml</c>
    /// leaves the document promising an alert that no longer fires, and a number left behind after a
    /// rule was added says nothing watches a counter that is.
    /// </summary>
    [Fact]
    public void The_runbook_names_as_many_alert_rules_as_the_rules_file_holds()
    {
        var alerts = Regex.Matches(RepositoryFile(RulesPath), @"(?m)^ *- alert: ").Count;

        // A count below twenty is written as a word, and the sentence wraps at eighty columns, so
        // the line breaks go and the word is what is looked for.
        string[] words =
        [
            "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
            "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen",
            "eighteen", "nineteen",
        ];

        Assert.InRange(alerts, 1, words.Length);

        var sentence = Regex.Match(Regex.Replace(Runbook(), @"\s+", " "), @"[^.]*rules\.yml[^.]*\.");
        var word = words[alerts - 1];

        Assert.True(
            Regex.IsMatch(sentence.Value, $@"\b{word}\b"),
            $"{RunbookPath} names {RulesPath} without saying it holds {word} alert rules: {sentence.Value}");
    }

    [Fact]
    public void The_runbook_names_the_limit_of_outbox_rows_written_before_the_customer_id_column()
    {
        var doc = Runbook();

        Assert.Contains("Rows written before the `customer_id` column existed have no id", doc, StringComparison.Ordinal);
        Assert.Contains("delete that row", doc, StringComparison.Ordinal);
    }

    private static string Default(string script, string name)
    {
        var match = Regex.Match(script, @"\$\{" + name + @":-([^}]+)\}");

        Assert.True(match.Success, $"The script no longer defaults {name}.");

        return match.Groups[1].Value;
    }

    /// <summary>
    /// The pack's services and their blocks, found by the two-space name a service is written at.
    /// Nothing is spelled here: the test compares the pack with the runbook, not with this file.
    /// </summary>
    private static Dictionary<string, string> Services()
    {
        var pack = Pack();

        // Only the service list: the anchors above it hold keys at the same depth (`args:`, `tmpfs:`,
        // `ConnectionStrings__Rma:`), and they are settings rather than services.
        var section = pack[pack.IndexOf("\nservices:\n", StringComparison.Ordinal)..];
        var volumes = section.IndexOf("\nvolumes:\n", StringComparison.Ordinal);

        if (volumes > 0)
        {
            section = section[..volumes];
        }

        var markers = Regex.Matches(section, @"(?m)^  ([a-z][a-z0-9-]*):\n");
        var services = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var index = 0; index < markers.Count; index++)
        {
            var start = markers[index].Index + markers[index].Length;
            var end = index + 1 < markers.Count ? markers[index + 1].Index : section.Length;

            services[markers[index].Groups[1].Value] = section[start..end];
        }

        Assert.True(services.Count >= 6, $"{PackPath} no longer defines the six services the runbook has steps for.");

        return services;
    }

    private static string ServiceBlock(string service)
    {
        var services = Services();

        Assert.True(services.TryGetValue(service, out var block), $"{PackPath} no longer defines {service}.");

        return block!;
    }

    private static string Runbook() => RepositoryFile(RunbookPath);

    private static string Pack() => RepositoryFile(PackPath);

    private static string Script(string relativePath) => RepositoryFile(relativePath);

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
