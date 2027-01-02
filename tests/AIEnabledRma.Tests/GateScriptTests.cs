namespace AIEnabledRma.Tests;

/// <summary>
/// The gates are shell scripts, so their properties are strings. Each assertion here is a decision
/// that would otherwise survive only in a comment.
/// </summary>
/// <remarks>
/// The workflow is readable by anyone with the repository; a failing run's log is not, and the checks
/// these scripts perform are the only readable account of what the gate does. The assertions are
/// deliberately about intent rather than formatting: the local gate runs the same checks CI
/// runs, the image gate compares the commit label and knows the tool server carries no corpus, and
/// the auth gate generates an admin password instead of logging in with the one in the repository.
/// </remarks>
public sealed class GateScriptTests
{
    private static string Script(string name) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), "scripts", name));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !(Directory.Exists(Path.Combine(directory.FullName, "knowledge-base"))
                    && File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx"))))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return directory!.FullName;
    }

    [Fact]
    public void The_local_gate_runs_the_same_checks_as_ci()
    {
        var script = Script("verify-all.sh");

        Assert.Contains("./scripts/verify-auth.sh", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/verify-images.sh", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/verify-proxy.sh", script, StringComparison.Ordinal);
        Assert.Contains("dotnet test AIEnabledRma.slnx --no-build", script, StringComparison.Ordinal);

        // The build-and-test job also refuses a model that disagrees with its migrations and a
        // dependency with a known advisory. Without those here, a local pass means less than a CI
        // pass, and the difference stays invisible until the deployment or the next audit. The
        // workflow is the source of the list, so this fails when CI gains a step the local gate
        // does not have as well as when the local gate drops one.
        var workflow = File.ReadAllText(
            Path.Combine(RepositoryRoot(), ".github", "workflows", "ci.yml"));

        foreach (var check in new[]
                 {
                     "dotnet tool restore",
                     "dotnet ef migrations has-pending-model-changes",
                     "dotnet list AIEnabledRma.slnx package --vulnerable --include-transitive",
                     "has the following vulnerable packages",
                 })
        {
            Assert.Contains(check, workflow, StringComparison.Ordinal);
            Assert.Contains(check, script, StringComparison.Ordinal);
        }

        // The restore drill is a gate now, not a script somebody remembers: last in the default set
        // here, and its own job in CI. Migrations are forward-only and `reset --force` drops the
        // database, so this is the only check that speaks for the way back.
        Assert.Contains("./scripts/restore-drill.sh", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/verify-image-scan.sh", script, StringComparison.Ordinal);
        Assert.Contains("set -- suite auth images image-scan restore secrets release", script, StringComparison.Ordinal);
        Assert.Contains("restore-drill:", workflow, StringComparison.Ordinal);

        // CI has no age on the image, so it runs the drill through the script the docs give a machine
        // without it. The drill itself is still the command both gates run.
        Assert.Contains("run: ./scripts/with-age.sh ./scripts/restore-drill.sh", workflow, StringComparison.Ordinal);

        // The same wrapper is used by the scheduled copy of the drill, so its runner needs no
        // package step either.
        var scheduled = File.ReadAllText(Path.Combine(
            RepositoryRoot(), ".github", "workflows", "restore-drill-scheduled.yml"));
        Assert.Contains("./scripts/with-age.sh ./scripts/verify-all.sh restore", scheduled, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get install", scheduled, StringComparison.Ordinal);

        // The database and the skip check travel together: without a connection string the live
        // suites skip, and a green run that ran no database test is the failure the gate exists for.
        Assert.Contains("RMA_TEST_CONNECTION=", script, StringComparison.Ordinal);
        Assert.Contains("Skipped:", script, StringComparison.Ordinal);

        // The runbook points at it, or nobody who reads the documentation finds it.
        var runbook = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "mcp.md"));

        Assert.Contains("./scripts/verify-all.sh", runbook, StringComparison.Ordinal);

        // The suite's default shard count and its override are documented where an operator looks.
        var readme = File.ReadAllText(Path.Combine(RepositoryRoot(), "README.md"));
        Assert.Contains("RMA_GATE_SHARDS", runbook, StringComparison.Ordinal);
        Assert.Contains("RMA_GATE_SHARDS", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void The_local_gate_reports_its_wall_time_and_keeps_a_log()
    {
        var script = Script("verify-all.sh");

        Assert.Contains("VERIFY_ALL_LOG", script, StringComparison.Ordinal);
        Assert.Contains("LOG_PATH=${VERIFY_ALL_LOG:-$REPO_ROOT/artifacts/verify-all-", script, StringComparison.Ordinal);
        Assert.Contains("tee \"$LOG_PATH\"", script, StringComparison.Ordinal);
        Assert.Contains("wall time: %s s; log: %s", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_local_gate_records_the_tree_commit_state_and_checksum()
    {
        var script = Script("verify-all.sh");

        // A green log named a commit it was based on while the suite ran uncommitted files, so the
        // log now says both the commit and the state of the tree, with a checksum of its content.
        Assert.Contains("step \"checkout: commit, tree state and working-tree checksum\"", script, StringComparison.Ordinal);
        Assert.Contains("git rev-parse --verify HEAD", script, StringComparison.Ordinal);
        Assert.Contains("git status --porcelain", script, StringComparison.Ordinal);
        Assert.Contains("git ls-files -z --cached --others --exclude-standard", script, StringComparison.Ordinal);
        Assert.Contains("commit: %s", script, StringComparison.Ordinal);
        Assert.Contains("state: %s", script, StringComparison.Ordinal);
        Assert.Contains("checksum: %s", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_local_gate_logs_step_times_and_host_load()
    {
        var script = Script("verify-all.sh");

        // A browser or publish timeout under CPU contention read as a code failure in the log; the
        // load and the time each step took are now beside the result.
        Assert.Contains("host load: %s", script, StringComparison.Ordinal);
        Assert.Contains("previous step time: %s s", script, StringComparison.Ordinal);
        Assert.Contains("last step time: %s s", script, StringComparison.Ordinal);
        Assert.Contains("/proc/loadavg", script, StringComparison.Ordinal);
        Assert.Contains("Win32_Processor", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Old_gate_logs_have_a_cleanup_rule_that_keeps_recorded_evidence()
    {
        var script = Script("prune-artifacts.sh");

        Assert.Contains("artifacts/verify-all-*.log", script, StringComparison.Ordinal);
        Assert.Contains("KEEP=${KEEP:-10}", script, StringComparison.Ordinal);
        Assert.Contains("grep -qF -- \"$base\" progress.md", script, StringComparison.Ordinal);
        Assert.Contains("--delete", script, StringComparison.Ordinal);
        Assert.Contains("use --delete to remove", script, StringComparison.Ordinal);

        var runbook = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "mcp.md"));
        Assert.Contains("./scripts/prune-artifacts.sh", runbook, StringComparison.Ordinal);
    }

    [Fact]
    public void A_fast_pre_push_check_runs_the_build_and_the_tests_a_diff_reaches()
    {
        var script = Script("pre-push.sh");

        // The full gate is about 40 minutes. This check is not a gate: it runs the cheap rules, the
        // locked build, and the tests the diff can reach, and says so.
        Assert.Contains("not a gate", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/check-line-endings.sh", script, StringComparison.Ordinal);
        Assert.Contains("git diff --check", script, StringComparison.Ordinal);
        Assert.Contains("bash -n", script, StringComparison.Ordinal);
        Assert.Contains("dotnet restore AIEnabledRma.slnx --locked-mode", script, StringComparison.Ordinal);
        Assert.Contains("dotnet build AIEnabledRma.slnx --no-restore -warnaserror", script, StringComparison.Ordinal);
        Assert.Contains("dotnet test tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --no-build", script, StringComparison.Ordinal);

        // The mapping is the same one the pull-request mutation gate uses, not a second copy.
        Assert.Contains("scripts/mutation-touched.sh", script, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName!~HybridScaleTests", script, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName!~BrowserChatTests", script, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName!~PublishLayoutTests", script, StringComparison.Ordinal);

        var runbook = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "mcp.md"));
        Assert.Contains("./scripts/pre-push.sh", runbook, StringComparison.Ordinal);
    }

    [Fact]
    public void The_auth_gate_runs_in_its_own_compose_project_and_ports_by_default()
    {
        var script = Script("verify-auth.sh");

        // The gate used to reuse a running development stack and recreate its Keycloak container.
        // Its own project, data directory and ports keep the gate away from that stack.
        Assert.Contains("export COMPOSE_PROJECT_NAME=${COMPOSE_PROJECT_NAME:-aienabledrma-auth-gate}", script, StringComparison.Ordinal);
        Assert.Contains("export POSTGRES_DATA_DIR=${POSTGRES_DATA_DIR:-./data/pgdata-auth-gate}", script, StringComparison.Ordinal);
        Assert.Contains("KEYCLOAK_PORT=${KEYCLOAK_PORT:-18080}", script, StringComparison.Ordinal);
        Assert.Contains("MCP_HTTP_PORT=${MCP_HTTP_PORT:-15080}", script, StringComparison.Ordinal);
        Assert.Contains("POSTGRES_PORT=${POSTGRES_PORT:-15432}", script, StringComparison.Ordinal);
        Assert.Contains("export KEYCLOAK_PORT MCP_HTTP_PORT POSTGRES_PORT", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_optional_shard_gate_prints_its_log_and_fails_on_a_failed_shard()
    {
        var script = Script("verify-all.sh");

        // Opt-in shard mode: every shard gets its own filter and log, the logs are joined into the
        // log the guards read, and the joined log is printed before any failure exit so a failed
        // shard can be diagnosed after the temporary copy is gone.
        Assert.Contains("RMA_GATE_SHARDS", script, StringComparison.Ordinal);
        Assert.Contains("scripts/test-shard.sh", script, StringComparison.Ordinal);
        Assert.Contains("scripts/test-shard-weights.tsv", script, StringComparison.Ordinal);
        Assert.Contains("cat test-shard-*.log > test.log", script, StringComparison.Ordinal);
        Assert.Contains("cat test.log", script, StringComparison.Ordinal);
        Assert.Contains("wait \"$pid\" || shard_failed=1", script, StringComparison.Ordinal);
        Assert.Contains("shard_failed", script, StringComparison.Ordinal);

        // The default is 4 shards on a Docker host with at least 4 CPUs and 4 GiB, serial otherwise,
        // and RMA_GATE_SHARDS still overrides it. Each shard gets its own PostgreSQL server, the way
        // each CI shard gets its own service container.
        Assert.Contains("docker info --format '{{.NCPU}}'", script, StringComparison.Ordinal);
        Assert.Contains("docker info --format '{{.MemTotal}}'", script, StringComparison.Ordinal);
        Assert.Contains("RMA_SUITE_DB", script, StringComparison.Ordinal);
        Assert.Contains("Host=$RMA_SUITE_DB-$shard;", script, StringComparison.Ordinal);
        Assert.Contains("remove_shard_databases", script, StringComparison.Ordinal);
        Assert.Contains("pg_isready -h 127.0.0.1 -U rmauser -d rmadev", script, StringComparison.Ordinal);
        Assert.Contains("database_ready", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shard_default_follows_the_docker_host_and_refuses_a_bad_override()
    {
        using var gate = new GateFixture();

        var (fourExit, four) = gate.RunGate("four.log", extra: new Dictionary<string, string>
        {
            ["FAKE_DOCKER_CALLS"] = gate.CallsPath("four-calls.txt"),
        });
        Assert.NotEqual(0, fourExit);
        Assert.True(four.Contains("suite: 4 test shard(s)", StringComparison.Ordinal), four);
        Assert.False(Directory.Exists(gate.LockDirectory));
        Assert.True(File.Exists(gate.CleanupLockReport), "cleanup never removed the network");
        Assert.Equal("held", File.ReadAllText(gate.CleanupLockReport).Trim());

        // A non-default lock path scopes the container and network names to that path, so a
        // second run with another lock value cannot remove this run's containers.
        var calls = File.ReadAllLines(gate.CallsPath("four-calls.txt"));
        var networkCreate = calls.Single(line => line.StartsWith("network create ", StringComparison.Ordinal));
        var networkName = networkCreate["network create ".Length..];
        var lockSuffix = networkName["rma-verify-all".Length..];
        Assert.Matches("^-[0-9a-f]+$", lockSuffix);
        var databaseName = "rma-verify-all-pg" + lockSuffix + "-1";
        Assert.Contains(
            calls,
            line => line.Contains("--name " + databaseName + " --network " + networkName, StringComparison.Ordinal));
        var networkRemove = calls.Single(line => line.StartsWith("network rm ", StringComparison.Ordinal));
        Assert.Equal(networkName, networkRemove["network rm ".Length..]);

        var (oneExit, one) = gate.RunGate("one.log", "2");
        Assert.NotEqual(0, oneExit);
        Assert.True(one.Contains("suite: 1 test shard(s)", StringComparison.Ordinal), one);

        // Leading zeros are not positive integers: they reach seq and produce no shard.
        var badValues = new[] { "abc", "0", "00" };
        for (var index = 0; index < badValues.Length; index++)
        {
            var (badExit, bad) = gate.RunGate(
                $"bad-{index}.log",
                extra: new Dictionary<string, string> { ["RMA_GATE_SHARDS"] = badValues[index] });
            Assert.Equal(1, badExit);
            Assert.True(bad.Contains("RMA_GATE_SHARDS must be a positive integer", StringComparison.Ordinal), bad);
            Assert.DoesNotContain("test shard(s)", bad, StringComparison.Ordinal);
        }

        // A live lock refuses a second run before it touches any container or writes a log.
        // The lock lives outside the checkout, because the container names are shared by every
        // checkout on this machine.
        gate.ResetLock();
        var sleeper = StartLockHolder(gate.LockOwner);
        try
        {
            var (lockedExit, _, lockedError) = gate.RunPortable("locked.log");
            Assert.Equal(1, lockedExit);
            Assert.Contains("another verify-all run is active", lockedError, StringComparison.Ordinal);
            Assert.False(File.Exists(gate.LogPath("locked.log")));
            Assert.True(File.Exists(gate.LockOwner), "the refused run removed another run's lock");
        }
        finally
        {
            gate.StopHolder(sleeper);
        }

        // A lock left by a dead process is taken over, and the run removes its own lock on exit.
        gate.ResetLock();
        File.WriteAllText(gate.LockOwner, "999999\n");
        var (staleExit, stale) = gate.RunGate("stale.log");
        Assert.NotEqual(0, staleExit);
        Assert.True(stale.Contains("suite: 4 test shard(s)", StringComparison.Ordinal), stale);
        Assert.False(Directory.Exists(gate.LockDirectory), "the run did not remove its lock on exit");

        // A lock folder whose owner file never appeared or holds no PID is from a killed run;
        // the next run clears it instead of reporting a live run forever.
        foreach (var (name, ownerText) in new[] { ("empty", (string?)null), ("malformed", "not-a-pid\n") })
        {
            gate.ResetLock();
            if (ownerText is not null)
            {
                File.WriteAllText(gate.LockOwner, ownerText);
            }
            var (recoverExit, recover) = gate.RunGate($"{name}-lock.log");
            Assert.NotEqual(0, recoverExit);
            Assert.True(recover.Contains("suite: 4 test shard(s)", StringComparison.Ordinal), recover);
            Assert.False(Directory.Exists(gate.LockDirectory), $"the run did not clear the {name} lock");
        }

        // A recycled PID has a different kernel start time, so its lock is stale too.
        if (Directory.Exists("/proc"))
        {
            gate.ResetLock();
            var holder = StartLockHolder(gate.LockOwner);
            try
            {
                File.WriteAllText(Path.Combine(gate.LockDirectory, "start"), "1\n");
                var (recycledExit, recycled) = gate.RunGate("recycled.log");
                Assert.NotEqual(0, recycledExit);
                Assert.True(recycled.Contains("suite: 4 test shard(s)", StringComparison.Ordinal), recycled);
                Assert.False(Directory.Exists(gate.LockDirectory), "the run did not take over the recycled lock");
            }
            finally
            {
                gate.StopHolder(holder);
            }
        }

        // Without /proc a PID cannot be tied to a start time, so a live PID stays a live lock.
        // RMA_GATE_PROC_ROOT points the lookup at an absent folder so this fallback runs on a
        // Linux host too.
        gate.ResetLock();
        var noProcHolder = StartLockHolder(gate.LockOwner);
        try
        {
            File.WriteAllText(Path.Combine(gate.LockDirectory, "start"), "1\n");
            var noProcRoot = gate.FileIn("no-proc").Replace('\\', '/');
            var (noProcExit, _, noProcError) = gate.RunPortable(
                "recycled-no-proc.log",
                extra: new Dictionary<string, string> { ["RMA_GATE_PROC_ROOT"] = noProcRoot });
            Assert.Equal(1, noProcExit);
            Assert.Contains("another verify-all run is active", noProcError, StringComparison.Ordinal);
            Assert.True(File.Exists(gate.LockOwner), "the no-/proc run removed a live lock");
            Assert.False(File.Exists(gate.LogPath("recycled-no-proc.log")));
        }
        finally
        {
            gate.StopHolder(noProcHolder);
        }
    }

    private sealed class GateFixture : IDisposable
    {
        private readonly DirectoryInfo directory;
        private readonly string basePath;
        private readonly string lockPath;

        public GateFixture()
        {
            directory = Directory.CreateTempSubdirectory("rma-gate-shards-");
            Repo = Path.Combine(directory.FullName, "repo");
            var bin = Path.Combine(directory.FullName, "bin");
            var scripts = Directory.CreateDirectory(Path.Combine(Repo, "scripts")).FullName;
            Directory.CreateDirectory(bin);

            foreach (var name in new[] { "verify-all.sh", "check-line-endings.sh", "validation-lib.sh", "gate-lock-lib.sh" })
            {
                File.Copy(Path.Combine(RepositoryRoot(), "scripts", name), Path.Combine(scripts, name));
            }

            WriteFakeDocker(Path.Combine(bin, "docker"));
            InitGateRepo(Repo);

            basePath = bin + ":" + Environment.GetEnvironmentVariable("PATH");
            var lockRoot = Path.Combine(directory.FullName, "lockroot");
            LockDirectory = Path.Combine(lockRoot, "rma-verify-all.lock");
            Directory.CreateDirectory(lockRoot);
            lockPath = LockDirectory.Replace('\\', '/');
            LockOwner = Path.Combine(LockDirectory, "owner");
        }

        public string Repo { get; }

        public string LockDirectory { get; }

        public string LockOwner { get; }

        public string CleanupLockReport => FileIn("cleanup-lock.txt");

        public string FileIn(string name) => Path.Combine(directory.FullName, name);

        public string LogPath(string logName) => FileIn(logName);

        public string CallsPath(string name) => FileIn(name);

        public void ResetLock()
        {
            if (Directory.Exists(LockDirectory))
            {
                Directory.Delete(LockDirectory, recursive: true);
            }
            Directory.CreateDirectory(LockDirectory);
        }

        public (int ExitCode, string Log) RunGate(string logName, string ncpu = "4", Dictionary<string, string>? extra = null)
        {
            var (exitCode, _, _) = RunPortable(logName, ncpu, extra);
            return (exitCode, File.ReadAllText(LogPath(logName)));
        }

        public (int ExitCode, string Output, string Error) RunPortable(
            string logName,
            string ncpu = "4",
            Dictionary<string, string>? extra = null)
        {
            var environment = new Dictionary<string, string>
            {
                ["PATH"] = basePath,
                ["RMA_VERIFY_ALL_LOCK"] = lockPath,
                ["CLEANUP_LOCK_REPORT"] = CleanupLockReport,
                ["VERIFY_ALL_LOG"] = LogPath(logName),
                ["FAKE_DOCKER_NCPU"] = ncpu,
                ["FAKE_DOCKER_MEMORY"] = "5159567360",
            };
            if (extra is not null)
            {
                foreach (var (name, value) in extra)
                {
                    environment[name] = value;
                }
            }
            return TestRepo.RunScript("scripts/verify-all.sh", ["suite"], environment, workingDirectory: Repo);
        }

        public void StopHolder(System.Diagnostics.Process holder)
        {
            if (!holder.HasExited)
            {
                holder.Kill(entireProcessTree: true);
            }
            holder.Dispose();
            if (Directory.Exists(LockDirectory))
            {
                Directory.Delete(LockDirectory, recursive: true);
            }
        }

        public void Dispose()
        {
            if (Directory.Exists(directory.FullName))
            {
                directory.Delete(recursive: true);
            }
        }
    }

    private static void WriteFakeDocker(string path)
    {
        File.WriteAllText(
            path,
            "#!/usr/bin/env bash\n"
            + "if [ -n \"${FAKE_DOCKER_CALLS:-}\" ]; then echo \"$*\" >> \"$FAKE_DOCKER_CALLS\"; fi\n"
            + "if [ \"$1\" = \"info\" ]; then\n"
            + "    case \"$3\" in\n"
            + "        '{{.NCPU}}') printf '%s\\n' \"${FAKE_DOCKER_NCPU:-0}\" ;;\n"
            + "        '{{.MemTotal}}') printf '%s\\n' \"${FAKE_DOCKER_MEMORY:-0}\" ;;\n"
            + "    esac\n"
            + "    exit 0\n"
            + "fi\n"
            + "if [ \"$1\" = \"network\" ] && [ \"$2\" = \"rm\" ] && [ -n \"${CLEANUP_LOCK_REPORT:-}\" ]; then\n"
            + "    if [ -f \"${RMA_VERIFY_ALL_LOCK:-/tmp/rma-verify-all.lock}/owner\" ]; then printf 'held\\n' > \"$CLEANUP_LOCK_REPORT\"; else printf 'free\\n' > \"$CLEANUP_LOCK_REPORT\"; fi\n"
            + "fi\n"
            + "if [ \"$1\" = \"run\" ]; then exit 1; fi\n"
            + "exit 0\n");
        TestRepo.MakeExecutable(path);
    }

    private static void InitGateRepo(string repo)
    {
        RunGit(repo, "init", "-q");
        RunGit(repo, "config", "core.autocrlf", "false");
        RunGit(repo, "config", "user.email", "test@example.invalid");
        RunGit(repo, "config", "user.name", "Gate Shards Test");
        RunGit(repo, "add", "-A");
        RunGit(repo, "update-index", "--chmod=+x", "scripts/verify-all.sh", "scripts/check-line-endings.sh");
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var (exit, output, error) = TestRepo.RunCommand("git", arguments, workingDirectory);

        Assert.True(exit == 0, $"git {string.Join(' ', arguments)} failed: {output}\n{error}");
    }

    private static System.Diagnostics.Process StartLockHolder(string ownerFile)
    {
        var start = new System.Diagnostics.ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("printf '%s\\n' \"$$\" > \"$1\"; exec sleep 300");
        start.ArgumentList.Add("bash");
        start.ArgumentList.Add(ownerFile.Replace('\\', '/'));
        var process = System.Diagnostics.Process.Start(start)
            ?? throw new InvalidOperationException("bash could not be started.");

        for (var attempt = 0; attempt < 100 && !File.Exists(ownerFile); attempt++)
        {
            Thread.Sleep(50);
        }

        if (!File.Exists(ownerFile))
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            process.Dispose();
        }
        Assert.True(File.Exists(ownerFile), "the lock holder did not write its PID");
        return process;
    }

    [Fact]
    public void The_linux_checkout_gate_clones_the_commit_and_checks_it_in_a_container()
    {
        var script = Script("verify-linux-checkout.sh");

        // A clone with Linux defaults checks out the tracked tree the way CI sees it: LF, modes
        // from the index, no untracked file. The script checks the rules, the executable bit and
        // the build; the full suite stays in verify-all.sh suite.
        Assert.Contains("git clone", script, StringComparison.Ordinal);
        Assert.Contains("git status --porcelain", script, StringComparison.Ordinal);
        Assert.Contains("reads HEAD only", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/check-line-endings.sh", script, StringComparison.Ordinal);
        Assert.Contains("bash -n", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/handover-status.sh --closed-only", script, StringComparison.Ordinal);
        Assert.Contains("dotnet restore AIEnabledRma.slnx --locked-mode", script, StringComparison.Ordinal);
        Assert.Contains("dotnet build AIEnabledRma.slnx --no-restore -warnaserror", script, StringComparison.Ordinal);
        Assert.Contains("docker is required", script, StringComparison.Ordinal);
        Assert.DoesNotContain("rma-verify-all-nuget", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_scheduled_drill_verifies_the_age_proofs_with_a_pinned_verifier()
    {
        var workflow = File.ReadAllText(Path.Combine(
            RepositoryRoot(), ".github", "workflows", "restore-drill-scheduled.yml"));
        var script = Script("verify-age-proof.sh");

        Assert.Contains("sigsum.org/sigsum-go/cmd/sigsum-verify@v0.13.1", workflow, StringComparison.Ordinal);
        Assert.Contains("./scripts/verify-age-proof.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("sigsum-generic-2025-1", script, StringComparison.Ordinal);
        Assert.Contains("tampered copy is refused", script, StringComparison.Ordinal);

        // The proof check is its own job, so its failure cannot be reported as a restore-drill
        // failure on the run page.
        Assert.Contains("verify-age-proofs:", workflow, StringComparison.Ordinal);
        var proofsJob = workflow.IndexOf("verify-age-proofs:", StringComparison.Ordinal);
        var drillJob = workflow.IndexOf("restore-drill:", StringComparison.Ordinal);
        var proofStep = workflow.IndexOf("./scripts/verify-age-proof.sh", StringComparison.Ordinal);
        var restoreStep = workflow.IndexOf("./scripts/with-age.sh ./scripts/verify-all.sh restore", StringComparison.Ordinal);
        Assert.True(proofsJob >= 0 && drillJob > proofsJob, "verify-age-proofs is not a job before restore-drill");
        Assert.True(proofStep > proofsJob && proofStep < drillJob, "the proof step is not in the verify-age-proofs job");
        Assert.True(restoreStep > drillJob, "the restore step is not in the restore-drill job");
    }

    [Fact]
    public void The_local_gate_runs_the_secret_scan_and_the_release_rehearsal()
    {
        var script = Script("verify-all.sh");
        var workflow = File.ReadAllText(
            Path.Combine(RepositoryRoot(), ".github", "workflows", "secrets.yml"));

        Assert.Contains("set -- suite auth images image-scan restore secrets release", script, StringComparison.Ordinal);
        Assert.Contains("image-scan) image_scan ;;", script, StringComparison.Ordinal);
        Assert.Contains("secrets) secrets ;;", script, StringComparison.Ordinal);
        Assert.Contains("release) release ;;", script, StringComparison.Ordinal);
        Assert.Contains("./scripts/release-rehearsal.sh", script, StringComparison.Ordinal);

        // The local scan is the CI scan: same pinned scanner image, config and history range.
        var digest = System.Text.RegularExpressions.Regex.Match(
            workflow, @"zricethezav/gitleaks@sha256:[0-9a-f]{64}");
        Assert.True(digest.Success, "secrets.yml no longer names a digest-pinned gitleaks image");
        Assert.Contains(digest.Value, script, StringComparison.Ordinal);

        foreach (var part in new[]
                 {
                     "--log-opts=--all",
                     "--config /repo/.gitleaks.toml",
                     "--redact",
                     "--exit-code 1",
                     "-e GIT_CONFIG_VALUE_0=/repo",
                     "docker is required",
                 })
        {
            Assert.Contains(part, script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_seven_required_checks_on_main_are_workflow_jobs()
    {
        var root = RepositoryRoot();
        var jobs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in new[] { "ci.yml", "release-rehearsal.yml", "secrets.yml" })
        {
            foreach (var job in WorkflowJobs(File.ReadAllText(
                         Path.Combine(root, ".github", "workflows", file))))
            {
                jobs.Add(job);
            }
        }

        // The names branch protection requires on main. A rename in a workflow removes the check
        // rather than failing it, which leaves every pull request blocked with no failing test.
        foreach (var check in new[]
                 {
                     "build-and-test",
                     "image-scan",
                     "auth-flows",
                     "runtime-images",
                     "restore-drill",
                     "release-rehearsal",
                     "history",
                 })
        {
            Assert.Contains(check, jobs);
        }
    }

    private static IEnumerable<string> WorkflowJobs(string workflow)
    {
        var jobs = new List<string>();
        var inJobs = false;

        foreach (var raw in workflow.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.TrimEnd('\r');

            if (line == "jobs:")
            {
                inJobs = true;
                continue;
            }

            if (!inJobs)
            {
                continue;
            }

            if (line.Length > 0 && line[0] != ' ' && !line.StartsWith('#'))
            {
                break;
            }

            // A job is a two-space key under jobs; a job-level name: is four spaces.
            if (line.Length > 3
                && line[0] == ' '
                && line[1] == ' '
                && line[2] != ' '
                && line.EndsWith(':')
                && System.Text.RegularExpressions.Regex.IsMatch(line[2..^1], "^[A-Za-z0-9_-]+$"))
            {
                jobs.Add(line[2..^1]);
            }
            else if (line.StartsWith("    name: ", StringComparison.Ordinal))
            {
                jobs.Add(line[10..].Trim().Trim('"', '\''));
            }
        }

        return jobs;
    }

    /// <summary>
    /// The extra local rehearsals ran only by hand, so a path that broke from outside the repository
    /// had no schedule to notice it. This weekly job runs the same command the runbook gives, with
    /// the heavy pack and restore drills left to the gates that already run them, and nightly-alert
    /// watches it with the other scheduled workflows.
    /// </summary>
    [Fact]
    public void A_schedule_runs_the_extra_local_rehearsals_without_owner_accounts()
    {
        var workflow = File.ReadAllText(Path.Combine(
            RepositoryRoot(), ".github", "workflows", "local-rehearsals-scheduled.yml"));

        Assert.Contains("cron: \"17 5 * * 3\"", workflow, StringComparison.Ordinal);
        Assert.Contains("./scripts/local-owner-drill.sh --skip-pack --skip-restore", workflow, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes:", workflow, StringComparison.Ordinal);
        Assert.Contains("GITHUB_STEP_SUMMARY", workflow, StringComparison.Ordinal);
        Assert.Contains("tee drill.log", workflow, StringComparison.Ordinal);
        Assert.Contains("Paste this entry into", workflow, StringComparison.Ordinal);
        Assert.Contains("scripts/record-drill-pass.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("all requested local owner drill checks passed", workflow, StringComparison.Ordinal);
        Assert.Contains("read permission", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("push:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request:", workflow, StringComparison.Ordinal);

        var alert = File.ReadAllText(Path.Combine(
            RepositoryRoot(), ".github", "workflows", "nightly-alert.yml"));
        Assert.Contains("      - local-rehearsals-scheduled", alert, StringComparison.Ordinal);

        Assert.Contains(
            "\"local-rehearsals-scheduled.yml:192\"",
            Script("nightly-alert.sh"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The weekly workflow writes a run-page summary with shell inside the YAML. This test takes the
    /// summary step out of the workflow file, runs it with the job result filled in, and checks the
    /// ready progress entry in the summary for both outcomes.
    /// </summary>
    [Fact]
    public void The_local_rehearsal_workflow_summary_runs_and_extracts_the_ready_entry()
    {
        var workflow = File.ReadAllText(Path.Combine(
            RepositoryRoot(), ".github", "workflows", "local-rehearsals-scheduled.yml"))
            .ReplaceLineEndings("\n");
        var name = workflow.IndexOf("- name: Record the outcome on the run page", StringComparison.Ordinal);
        Assert.True(name >= 0, "the workflow no longer has the summary step");
        var run = workflow.IndexOf("run: |", name, StringComparison.Ordinal);
        Assert.True(run >= 0, "the summary step no longer has a shell block");

        var content = new List<string>();
        var indent = -1;
        foreach (var line in workflow[(run + "run: |".Length)..].Split('\n'))
        {
            if (line.Length == 0)
            {
                if (indent >= 0)
                {
                    content.Add(string.Empty);
                }

                continue;
            }

            var spaces = line.TakeWhile(c => c == ' ').Count();
            if (indent < 0)
            {
                indent = spaces;
            }

            if (spaces < indent)
            {
                break;
            }

            content.Add(line[indent..]);
        }

        var shell = string.Join("\n", content).TrimEnd();
        Assert.Contains("GITHUB_STEP_SUMMARY", shell, StringComparison.Ordinal);

        var directory = Directory.CreateTempSubdirectory("rma-workflow-summary-");

        try
        {
            File.WriteAllText(
                Path.Combine(directory.FullName, "drill.log"),
                "all requested local owner drill checks passed\n\n"
                + "Record this pass in progress.md:\n\n"
                + "### 2026-12-22 (local owner drill passed)\n\n"
                + "- `scripts/local-owner-drill.sh` passed: all requested local owner drill checks passed.\n"
                + "- `scripts/verify-proxy.sh` passed in the local owner drill.\n");

            var successScript = Path.Combine(directory.FullName, "summary-success.sh");
            File.WriteAllText(
                successScript,
                shell.Replace("${{ job.status }}", "success", StringComparison.Ordinal) + "\n");
            var summaryFile = Path.Combine(directory.FullName, "summary-success.md");
            var (exit, _, error) = TestRepo.RunScript(
                "summary-success.sh",
                [],
                new Dictionary<string, string> { ["GITHUB_STEP_SUMMARY"] = summaryFile.Replace('\\', '/') },
                workingDirectory: directory.FullName);
            Assert.True(exit == 0, error);
            var summary = File.ReadAllText(summaryFile);
            Assert.Contains("## Local owner drills passed", summary, StringComparison.Ordinal);
            Assert.Contains("### 2026-12-22 (local owner drill passed)", summary, StringComparison.Ordinal);
            Assert.Contains("- `scripts/local-owner-drill.sh` passed:", summary, StringComparison.Ordinal);
            Assert.Contains("- `scripts/verify-proxy.sh` passed", summary, StringComparison.Ordinal);
            Assert.Contains("all requested local owner drill checks passed", summary, StringComparison.Ordinal);
            Assert.Contains("scripts/record-drill-pass.sh", summary, StringComparison.Ordinal);

            var failureScript = Path.Combine(directory.FullName, "summary-failure.sh");
            File.WriteAllText(
                failureScript,
                shell.Replace("${{ job.status }}", "failure", StringComparison.Ordinal) + "\n");
            var failedSummaryFile = Path.Combine(directory.FullName, "summary-failure.md");
            var (failureExit, _, failureError) = TestRepo.RunScript(
                "summary-failure.sh",
                [],
                new Dictionary<string, string> { ["GITHUB_STEP_SUMMARY"] = failedSummaryFile.Replace('\\', '/') },
                workingDirectory: directory.FullName);
            Assert.True(failureExit == 0, failureError);
            var failedSummary = File.ReadAllText(failedSummaryFile);
            Assert.Contains("## Local owner drills failed", failedSummary, StringComparison.Ordinal);
            Assert.DoesNotContain("local owner drill passed)", failedSummary, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The "no tests ran" guard has to match the line the runner actually prints.
    /// </summary>
    /// <remarks>
    /// xunit's console summary says <c>Total tests: 412</c>. A check written against <c>Total:</c>
    /// never matches it, so the step that exists to catch a suite that ran nothing failed instead —
    /// and it failed the same way in CI, on a green run, for as long as nobody reached that step.
    /// </remarks>
    [Fact]
    public void The_no_tests_ran_guard_matches_the_summary_the_runner_prints()
    {
        var workflow = File.ReadAllText(
            Path.Combine(RepositoryRoot(), ".github", "workflows", "ci.yml"));

        Assert.Contains("Total tests:[[:space:]]+[1-9]", workflow, StringComparison.Ordinal);
        Assert.Contains("Total tests:[[:space:]]+[1-9]", Script("verify-all.sh"), StringComparison.Ordinal);

        // And the pattern matches the line the runner prints, not just itself: a guard proved only
        // by appearing in the file can still be wrong, which is exactly what it was. The pattern is
        // POSIX ERE for grep, and .NET has no POSIX character classes, so the one class it uses is
        // translated rather than the assertion skipped.
        var pattern = new System.Text.RegularExpressions.Regex("Total tests:[[:space:]]+[1-9]".Replace("[[:space:]]", "\\s"));

        var summary = string.Join(
            Environment.NewLine,
            ["Test Run Successful.", "Total tests: 412", "     Passed: 412"]);

        Assert.Matches(pattern, summary);
        Assert.DoesNotMatch(pattern, "Total tests: 0");
    }

    [Fact]
    public void The_image_gate_boots_both_corpus_hosts_on_their_corpus()
    {
        var script = Script("verify-images.sh");

        // Counting files proves the COPY list, not the load. The gate starts each image that reads
        // the corpus through its own entrypoint in Production — the environment where a drifted
        // corpus is a startup failure — and reads the count the host logs. The RAG host is the
        // second reader: leaving it out let its corpus be present and unusable with nothing
        // noticing, which is the state the image file checks cannot see.
        Assert.Contains("boot_smoke \"Web\" \"$WEB_IMAGE\"", script, StringComparison.Ordinal);
        Assert.Contains("boot_smoke \"RAG\" \"$RAG_IMAGE\"", script, StringComparison.Ordinal);
        Assert.Contains("AIEnabledRma.Web.dll", script, StringComparison.Ordinal);
        Assert.Contains("AIEnabledRma.Rag.dll", script, StringComparison.Ordinal);

        // The drift case is a bind mount now, not a shell one-liner: the RAG image is chiseled and has
        // no /bin/sh to delete a file in. The entry point is asserted from the image's own config
        // instead of repeated in a command line, which also removes the way that command could name
        // an assembly the image does not run.
        Assert.Contains("docker image inspect -f '{{json .Config.Entrypoint}}'", script, StringComparison.Ordinal);
        Assert.Contains("entrypoint runs $assembly", script, StringComparison.Ordinal);
        Assert.Contains(":/app/knowledge-base:ro", script, StringComparison.Ordinal);
        Assert.DoesNotContain("SMOKE_ASSEMBLY", script, StringComparison.Ordinal);
        Assert.Contains("ASPNETCORE_ENVIRONMENT=Production", script, StringComparison.Ordinal);

        // The web image boots in Production, where an operator identity provider is required. A
        // smoke environment without it would exercise a host that cannot start, and the count the
        // gate reads would never appear.
        Assert.Contains("-e OperatorAuth__Authority=", script, StringComparison.Ordinal);
        Assert.Contains("-e OperatorAuth__ClientId=", script, StringComparison.Ordinal);
        Assert.Contains("\"$expected_articles article(s)\"", script, StringComparison.Ordinal);
        Assert.Contains("0 problem(s)", script, StringComparison.Ordinal);

        // The second case is the one that makes the first meaningful: the same image, one article
        // removed, must exit non-zero and say which manifest it does not match.
        // The article to remove is picked from the copy taken out of the image, which is the only copy
        // the host can edit now that the image has no shell.
        Assert.Contains("head -1 \"$damaged/knowledge-base/REVIEWED.sha256\"", script, StringComparison.Ordinal);
        Assert.Contains("REVIEWED.sha256", script, StringComparison.Ordinal);
        Assert.Contains("does not match", script, StringComparison.Ordinal);
        Assert.Contains("if [ \"$rc\" -ne 0 ]", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The RAG image runs on a chiseled runtime: no shell, no package manager, no debugger. That is
    /// what forced the gate's two file-based checks, so the base is pinned here rather than left to a
    /// comment — a tag would move under the next pull, and a digest for another architecture would not
    /// run here at all.
    /// </summary>
    [Fact]
    public void The_rag_runtime_is_a_pinned_chiseled_linux_amd64_base()
    {
        var dockerfile = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "src", "AIEnabledRma.Rag", "Dockerfile"));

        Assert.Contains(
            "mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:2721816bf06e13da5a162a9e3ee759ae475697f75730e25cca647976034896e0",
            dockerfile,
            StringComparison.Ordinal);

        // The full runtime this image used before, and the bare chiseled tag that would replace the
        // pinned digest with whatever is published next: either one puts tens of megabytes back into
        // the pull, silently.
        Assert.DoesNotContain("aspnet:10.0@sha256:12b1135f", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("aspnet:10.0-noble-chiseled AS runtime", dockerfile, StringComparison.Ordinal);

        // The absence of a shell is checked against the built image rather than assumed from the digest.
        Assert.Contains("check_no_shell \"RAG\"", Script("verify-images.sh"), StringComparison.Ordinal);

        // The libc6 patch stage retires itself: once the chiseled base carries the version the patch
        // installs, the build stops and says to remove the stage. A guard a later edit can delete is
        // a patch that stays in place, copying a package over a base that already has it.
        Assert.Contains("ARG LIBC6_FIXED=", dockerfile, StringComparison.Ordinal);
        Assert.Contains("Remove the libc6 stage from this Dockerfile", dockerfile, StringComparison.Ordinal);
    }

    /// <summary>
    /// The boot smoke must not need a database somebody else already started, and must not run against
    /// one whose development password the host refuses in Production.
    /// </summary>
    [Fact]
    public void The_image_gate_starts_its_own_database_for_the_boot_smoke()
    {
        var script = Script("verify-images.sh");

        Assert.Contains("PG_IMAGE=${PG_IMAGE:-pgvector/pgvector:pg16}", script, StringComparison.Ordinal);
        Assert.Contains("--name \"$SMOKE_PG\"", script, StringComparison.Ordinal);
        Assert.Contains("pg_isready", script, StringComparison.Ordinal);
        Assert.Contains("smoke_cleanup", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_image_gate_checks_the_commit_label_and_which_host_has_a_corpus()
    {
        var script = Script("verify-images.sh");

        Assert.Contains("org.opencontainers.image.revision", script, StringComparison.Ordinal);
        Assert.Contains("GIT_REVISION=$REVISION", script, StringComparison.Ordinal);

        // One expectation per image, and they differ on purpose: the Web host reads the corpus, the
        // tool server does not. A test that only said "both carry the corpus" is what made the
        // unused copy look verified.
        Assert.Contains("check_image \"MCP\"", script, StringComparison.Ordinal);
        Assert.Contains("check_image \"RAG\"", script, StringComparison.Ordinal);
        Assert.Contains("$MCP_IMAGE\" empty", script, StringComparison.Ordinal);
        Assert.Contains("$WEB_IMAGE\" corpus", script, StringComparison.Ordinal);
        Assert.Contains("$RAG_IMAGE\" corpus", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The image comparison that answered "what did the ORM move actually buy" was made by hand, so
    /// the answer lived in somebody's shell history. This pins the script that reproduces it and the
    /// progress entry that points at it: a number nobody can rerun is a number about the last time
    /// somebody remembered the commands.
    /// </summary>
    [Fact]
    public void The_rag_image_comparison_is_one_command_and_the_progress_entry_names_it()
    {
        var script = Script("rag-image-diff.sh");

        // Two revisions, each built from its own archived tree. A script that compared a revision
        // against the working tree would measure uncommitted work as well, which is the failure this
        // replaces.
        Assert.Contains("[ \"$#\" -eq 2 ]", script, StringComparison.Ordinal);
        Assert.Contains("git archive --format=tar", script, StringComparison.Ordinal);
        Assert.Contains("src/AIEnabledRma.Rag/Dockerfile", script, StringComparison.Ordinal);

        // The bytes come from the image's own layers, not from the size docker prints rounded: the
        // move this measures was just under 2% of the pull, which that column cannot show at all.
        Assert.Contains("docker save", script, StringComparison.Ordinal);

        // A saved layer is the compressed blob itself, so the uncompressed figure has to come from
        // decompressing it. Summing the blobs and calling that "uncompressed" puts the compression
        // number on both lines and makes two measurements of one quantity look like a saving.
        Assert.Contains("gzip.decompress", script, StringComparison.Ordinal);
        // The whole label, not the words "app layer": the header comment carries those too, and a
        // mutation that deleted the printed line passed every assertion when it was matched that way.
        Assert.Contains("app layer (COPY --from=build /app", script, StringComparison.Ordinal);
        Assert.Contains("whole image (sum of all layer blobs)", script, StringComparison.Ordinal);
        Assert.Contains("AIEnabledRma.Rag.dll", script, StringComparison.Ordinal);

        // A differing layer outside the app layer means the app-layer delta is not the whole story,
        // and the script says so rather than printing a tidy number.
        Assert.Contains("a layer outside it changed", script, StringComparison.Ordinal);

        var progress = File.ReadAllText(Path.Combine(RepositoryRoot(), "progress.md"));

        Assert.Contains("scripts/rag-image-diff.sh 05f80b5 8e74e61", progress, StringComparison.Ordinal);
    }

    /// <summary>
    /// The production pack has to resolve. It is a compose file whose required values are all
    /// placeholders in the example env; a renamed variable or a broken anchor turns a deployment into
    /// a parse error, and nothing else in this repository reads that file. Resolving and starting are
    /// different claims, so the second is asserted below.
    /// </summary>
    [Fact]
    public void Ci_resolves_the_production_pack_and_the_image_gate_starts_it()
    {
        var workflow = File.ReadAllText(
            Path.Combine(RepositoryRoot(), ".github", "workflows", "ci.yml"));

        // The resolve lives in the gate script, beside the check that every wait in the pack can
        // finish; CI runs the script, so both answers come from one place and one place can be tested.
        Assert.Contains("./scripts/verify-compose.sh", workflow, StringComparison.Ordinal);

        // The boot lives in the image gate, which this job runs: a resolve step that nobody follows
        // with a start is the gap this pair closes.
        Assert.Contains("./scripts/verify-images.sh", workflow, StringComparison.Ordinal);
    }

    /// <summary>
    /// A resolve alone accepts `condition: service_healthy` on a service with no healthcheck: the
    /// project parses and `up --no-start` creates the container, so the wait is discovered at
    /// deployment, against something that will never report a health state. The gate reads the
    /// resolved project instead — where anchors are expanded and defaults applied — and treats "no
    /// wait found" as a failure, because an emptied `depends_on` is the edit it exists to notice.
    /// </summary>
    [Fact]
    public void The_compose_gate_checks_that_every_healthy_wait_has_a_probe()
    {
        var script = Script("verify-compose.sh");

        // The resolve, from the example env, exactly as CI ran it before the check moved in here.
        Assert.Contains(
            "docker compose -f \"$PACK\" --env-file \"$ENV_FILE\"",
            script,
            StringComparison.Ordinal);
        Assert.Contains("ENV_FILE=${ENV_FILE:-deploy/prod.env.example}", script, StringComparison.Ordinal);
        Assert.Contains("config --format json", script, StringComparison.Ordinal);

        // The resolved project, not the source text: a healthcheck inherited through an anchor looks
        // absent in the file and is present after resolution.
        Assert.Contains("service_healthy", script, StringComparison.Ordinal);
        Assert.Contains("has no healthcheck", script, StringComparison.Ordinal);
        Assert.Contains("healthcheck with no test", script, StringComparison.Ordinal);

        // Nothing checked is a failed check, not a quiet pass.
        Assert.Contains("sys.exit(3)", script, StringComparison.Ordinal);
        Assert.Contains("the pack declares a service_healthy dependency", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// All three application services are brought up from the pack and the example env, not from a
    /// hand-built container with a throwaway database. The service definitions are what a deployment
    /// runs, so a required value the example forgot or an environment the host now refuses has to
    /// fail here, before anyone points a domain at it. Starting only the web service left the tool
    /// server and the RAG host unverified against their own production settings.
    /// </summary>
    [Fact]
    public void The_image_gate_starts_the_production_services_from_the_example_env()
    {
        var script = Script("verify-images.sh");

        Assert.Contains("docker-compose.prod.yml", script, StringComparison.Ordinal);
        Assert.Contains("--env-file deploy/prod.env.example", script, StringComparison.Ordinal);
        Assert.Contains("up -d --build $PROD_APP_SERVICES", script, StringComparison.Ordinal);

        // Each service is waited for by name and by the line it prints, and each is asserted to
        // still be running afterwards: a container that logged and exited has not booted.
        Assert.Contains("prod_wait_for_line web", script, StringComparison.Ordinal);
        Assert.Contains("prod_wait_for_line rag", script, StringComparison.Ordinal);
        Assert.Contains("prod_wait_for_line mcp", script, StringComparison.Ordinal);
        Assert.Contains("for service in $PROD_APP_SERVICES", script, StringComparison.Ordinal);
        Assert.Contains("prod_boot_smoke", script, StringComparison.Ordinal);

        // Its own project name and a down that removes the volumes: the check must not adopt a real
        // stack on the machine, and a database left between runs would make the next boot quieter
        // than a deployment's first one.
        Assert.Contains("PROD_PROJECT=rma-image-smoke-prod", script, StringComparison.Ordinal);
        Assert.Contains("down -v --rmi local", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The pack declares a readiness probe for each application host, and nothing ran any of them:
    /// the RAG container was serving /health while Docker called it unhealthy for eleven hours, and
    /// every check in the image gate was green the whole time. The gate now reads Docker's verdict on
    /// every service the pack starts, then runs the RAG probe by hand for each answer its exit code
    /// can give - the one host with a subcommand to run.
    /// </summary>
    /// <remarks>
    /// The closed port is the half that catches the other failure. A probe that answered 0 for a
    /// refused connection would mark a dead host servable for as long as the process lived, which is
    /// the original failure with the sign flipped, and no page would be sent either time.
    /// </remarks>
    [Fact]
    public void The_image_gate_asks_the_pack_whether_the_rag_host_is_ready()
    {
        var script = Script("verify-images.sh");

        // Docker's own verdict, read from the health status of the service the pack defines. The
        // command is not repeated here on purpose: a copy could drift from the shipped one and stay
        // green while the pack's probe stopped executing.
        Assert.Contains(".State.Health.Status", script, StringComparison.Ordinal);
        Assert.Contains("reports healthy", script, StringComparison.Ordinal);

        // Every service the pack starts, from one list. Web and mcp answer with the pack's bash
        // /dev/tcp probe where RAG answers with its own binary, and a bash that stopped executing
        // there would report what RAG's did - serving /health, unhealthy, and no check saying so.
        Assert.Contains("PROD_APP_SERVICES=\"web mcp rag\"", script, StringComparison.Ordinal);
        Assert.Contains("for service in $PROD_APP_SERVICES", script, StringComparison.Ordinal);
        Assert.Contains("prod_wait_for_health \"$service\"", script, StringComparison.Ordinal);

        // ...and the hand-run half stays on RAG: web and mcp have no probe subcommand, so running
        // anything by hand there would mean copying the pack's healthcheck into the gate, which is
        // the drift the line above exists to avoid. Two runs, the live port and the closed one.
        Assert.DoesNotContain("AIEnabledRma.Web.dll --health-check", script, StringComparison.Ordinal);
        Assert.DoesNotContain("AIEnabledRma.Mcp.dll --health-check", script, StringComparison.Ordinal);
        Assert.Equal(2, script.Split("AIEnabledRma.Rag.dll --health-check").Length - 1);

        // The exit code contract from both sides, against the container that is still running: 0 for
        // the live port, 1 for one nothing listens on, and the probe's own failure line rather than
        // any crash that happened to exit 1.
        Assert.Contains("dotnet AIEnabledRma.Rag.dll --health-check", script, StringComparison.Ordinal);
        Assert.Contains("-e ASPNETCORE_HTTP_PORTS=8081", script, StringComparison.Ordinal);
        Assert.Contains("exits 1 when nothing answers on the port", script, StringComparison.Ordinal);
        Assert.Contains("prod_compose ps -q rag", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The images a deployment runs are built by compose, whose build arguments were never set: web,
    /// mcp and rag all said `unknown`, so "which commit is this" had no answer from the pack. The
    /// pack passes the revision now, and the gate reads back both places it lands - the image label
    /// and the RAG host's first log line - because a container is what an operator can ask.
    /// </summary>
    [Fact]
    public void The_pack_builds_every_image_with_the_commit_it_was_built_from()
    {
        var pack = File.ReadAllText(Path.Combine(RepositoryRoot(), "docker-compose.prod.yml"));

        // One build definition, used by every service the pack builds: web, mcp, rag, the migrate
        // job and the reconcile job. A service that grew its own context block would quietly drop
        // the argument, which is the state this replaces.
        Assert.Contains("x-app-build: &app-build", pack, StringComparison.Ordinal);
        Assert.Contains("GIT_REVISION: ${GIT_REVISION:-unknown}", pack, StringComparison.Ordinal);
        Assert.Equal(5, pack.Split("<<: *app-build").Length - 1);

        foreach (var dockerfile in new[]
                 {
                     "src/AIEnabledRma.Web/Dockerfile",
                     "src/AIEnabledRma.Mcp/Dockerfile",
                     "src/AIEnabledRma.Rag/Dockerfile",
                     "tools/DbAdmin/Dockerfile",
                 })
        {
            Assert.Contains(dockerfile, pack, StringComparison.Ordinal);
        }

        // The label alone is not what a deployment can read: the RAG host publishes the same value
        // into its assembly and logs it, and the gate asserts the pack's build says so.
        var rag = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "src", "AIEnabledRma.Rag", "Dockerfile"));

        Assert.Contains("-p:GitRevision=$GIT_REVISION", rag, StringComparison.Ordinal);

        var gate = Script("verify-images.sh");

        Assert.Contains("AIEnabledRma.Rag revision $REVISION", gate, StringComparison.Ordinal);

        // And the other two hosts say it too: the label is on the image, the line is what a container
        // log carries, and a deployment reads the log.
        Assert.Contains("AIEnabledRma.Web revision $REVISION", gate, StringComparison.Ordinal);
        Assert.Contains("AIEnabledRma.Mcp revision $REVISION", gate, StringComparison.Ordinal);

        foreach (var host in new[] { "Web", "Mcp", "Rag" })
        {
            var hostFile = File.ReadAllText(Path.Combine(
                RepositoryRoot(), "src", "AIEnabledRma." + host, "Dockerfile"));

            Assert.Contains("-p:GitRevision=$GIT_REVISION", hostFile, StringComparison.Ordinal);

            // The ARG has to be declared in the same stage as the publish. An ARG does not cross a
            // FROM, and the label's copy sits in the runtime stage: without this one the property
            // expanded to nothing, the labels were right and all three logs said `unknown` - the
            // failure that shipped once.
            var declared = hostFile.IndexOf("ARG GIT_REVISION=unknown", StringComparison.Ordinal);
            var publish = hostFile.IndexOf("dotnet publish", StringComparison.Ordinal);

            Assert.True(declared >= 0 && declared < publish,
                host + " declares GIT_REVISION before the publish that reads it");

            var project = File.ReadAllText(Path.Combine(
                RepositoryRoot(), "src", "AIEnabledRma." + host, "AIEnabledRma." + host + ".csproj"));

            Assert.Contains("<AssemblyMetadata Include=\"GitRevision\" Value=\"$(GitRevision)\" />",
                project, StringComparison.Ordinal);
        }
        Assert.Contains("prod compose rag image is labelled with $REVISION", gate, StringComparison.Ordinal);

        // The documented path names the commit itself. A deploy line that needs an exported prefix is
        // how all three images said `unknown`: the pack cannot read git, and a command an operator
        // retypes is a command that loses it. The script resolves the sha and refuses when it cannot,
        // and both the pack's header and the README point at it.
        Assert.Contains("scripts/prod-up.sh", pack, StringComparison.Ordinal);

        var readme = File.ReadAllText(Path.Combine(RepositoryRoot(), "README.md"));

        Assert.Contains("scripts/prod-up.sh", readme, StringComparison.Ordinal);

        var prodUp = Script("prod-up.sh");

        Assert.Contains("GIT_REVISION=$(git rev-parse --verify HEAD", prodUp, StringComparison.Ordinal);
        Assert.Contains("GIT_REVISION=\"$GIT_REVISION\" docker compose", prodUp, StringComparison.Ordinal);
        Assert.Contains("exit 2", prodUp, StringComparison.Ordinal);
        Assert.Contains("./scripts/backup.sh backup", prodUp, StringComparison.Ordinal);
        Assert.Contains("up -d --no-build --wait", prodUp, StringComparison.Ordinal);
        Assert.Contains("./scripts/prod-rollback.sh", prodUp, StringComparison.Ordinal);
    }

    [Fact]
    public void The_auth_gate_generates_its_admin_password()
    {
        var script = Script("verify-auth.sh");

        // The master-realm admin can rewrite every client and user the realm commits, so it must not
        // be the `admin`/`admin` in this repository — the compose default stays for hands-on use, and
        // the gate stops relying on it.
        Assert.Contains("secrets.token_urlsafe", script, StringComparison.Ordinal);
        Assert.Contains("export KEYCLOAK_ADMIN_PASSWORD", script, StringComparison.Ordinal);
        Assert.DoesNotContain("KEYCLOAK_ADMIN_PASSWORD:-admin", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// The drill also runs on every push, which is exactly the day a backup path does not break. This
    /// schedule is the copy that runs when nobody pushed, and the parts pinned here are the ones that
    /// make it a report rather than a step: the cron, the command the runbook documents, a manual
    /// trigger, a timeout, and a run-page summary so a red night says what broke without a reviewer.
    /// </summary>
    [Fact]
    public void A_schedule_runs_the_restore_drill_without_a_push()
    {
        var workflow = File.ReadAllText(Path.Combine(
            RepositoryRoot(), ".github", "workflows", "restore-drill-scheduled.yml"));

        Assert.Contains("cron: \"17 2 * * *\"", workflow, StringComparison.Ordinal);
        Assert.Contains("./scripts/verify-all.sh restore", workflow, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes:", workflow, StringComparison.Ordinal);
        Assert.Contains("GITHUB_STEP_SUMMARY", workflow, StringComparison.Ordinal);

        // Not the direct script: the schedule has to run what a person runs, or it can stay green
        // while the documented command is broken.
        Assert.DoesNotContain("./scripts/restore-drill.sh", workflow, StringComparison.Ordinal);

        // Not a second copy on every merge: ci.yml's restore-drill job already pays for that, and a
        // schedule that also fired there would double the cost of the slowest gate.
        Assert.DoesNotContain("push:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request:", workflow, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AIEnabledRma.Mcp")]
    [InlineData("AIEnabledRma.Web")]
    public void Each_image_carries_the_commit_it_was_built_from(string project)
    {
        var dockerfile = File.ReadAllText(
            Path.Combine(RepositoryRoot(), "src", project, "Dockerfile"));

        Assert.Contains("ARG GIT_REVISION", dockerfile, StringComparison.Ordinal);
        Assert.Contains("LABEL org.opencontainers.image.revision=$GIT_REVISION", dockerfile, StringComparison.Ordinal);
    }
}
