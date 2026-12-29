namespace AIEnabledRma.Tests;

/// <summary>
/// The restore gate downloads `age` from GitHub before it runs the drill. These tests pin the
/// archive digests and prove a changed archive is refused before it is extracted.
/// </summary>
public sealed class WithAgeTests
{
    private const string WindowsAmd64 =
        "127128b0b996b289f83515cf623665c720260cbfbb3546fbf5954e5f50b7b45f";

    private const string LinuxAmd64 =
        "63d2f666efd5456eff86c956449ecb322f2b6eb6c5a5af4714ebb318650867cd";

    private const string LinuxArm64 =
        "2d6f8a8c3eb30f365103993601a71fce71e57eeccf6a4c43c42192f899eab436";

    [Fact]
    public void The_age_release_archives_carry_pinned_checksums()
    {
        var script = TestRepo.Script("with-age.sh");

        Assert.Contains(WindowsAmd64, script, StringComparison.Ordinal);
        Assert.Contains(LinuxAmd64, script, StringComparison.Ordinal);
        Assert.Contains(LinuxArm64, script, StringComparison.Ordinal);
        Assert.Contains("1.4.0:windows:amd64", script, StringComparison.Ordinal);
        Assert.Contains("1.4.0:linux:amd64", script, StringComparison.Ordinal);
        Assert.Contains("1.4.0:linux:arm64", script, StringComparison.Ordinal);
    }

    [Fact]
    public void A_checksum_mismatch_is_refused_before_extraction()
    {
        using var directory = new TemporaryDirectory();
        var bin = directory.CreateDirectory("bin");

        // Fake tools make the test independent of the host platform and of the host's sha256 tool.
        // They also hide any curl, so nothing on the network is touched.
        directory.WriteExecutable(
            "bin/curl",
            "#!/usr/bin/env bash\n"
            + "set -euo pipefail\n"
            + "out=\"\"\n"
            + "while [ \"$#\" -gt 0 ]; do\n"
            + "  if [ \"$1\" = \"-o\" ]; then out=$2; shift 2; else shift; fi\n"
            + "done\n"
            + "printf 'not the real age archive' > \"$out\"\n");
        directory.WriteExecutable(
            "bin/uname",
            "#!/usr/bin/env bash\n"
            + "case \"${1:-}\" in\n"
            + "  -s) echo Linux ;;\n"
            + "  -m) echo x86_64 ;;\n"
            + "  *) echo Linux ;;\n"
            + "esac\n");
        directory.WriteExecutable(
            "bin/sha256sum",
            "#!/usr/bin/env bash\n"
            + "printf '%064d  %s\\n' 0 \"${1:-}\"\n");
        var marker = Path.Combine(directory.Path, "command-ran");
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = bin + ":" + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty),
            ["TMPDIR"] = directory.Path,
            ["AGE_VERSION"] = "1.4.0",
        };

        var (exit, _, error) = TestRepo.RunScript("scripts/with-age.sh", ["touch", marker], environment);

        Assert.NotEqual(0, exit);
        Assert.Contains("SHA-256 mismatch", error, StringComparison.Ordinal);
        Assert.Contains($"expected {LinuxAmd64}", error, StringComparison.Ordinal);
        Assert.Contains("actual   " + new string('0', 64), error, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the command ran even though the archive checksum did not match");
    }

    [Fact]
    public void The_proof_check_accepts_a_matching_archive_and_refuses_a_tampered_copy()
    {
        using var directory = new TemporaryDirectory();
        var bin = directory.CreateDirectory("bin");
        WriteFakeCurl(bin);
        var verifier = Path.Combine(bin, "sigsum-verify");
        File.WriteAllText(
            verifier,
            "#!/usr/bin/env bash\n"
            + "set -euo pipefail\n"
            + "data=$(cat)\n"
            + "[ \"$data\" = \"REAL\" ]\n");
        MakeExecutable(verifier);
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = bin + ":" + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty),
            ["TMPDIR"] = directory.Path,
            ["AGE_VERSION"] = "1.4.0",
            ["SIGSUM_VERIFY"] = verifier,
        };

        var (exit, output, error) = TestRepo.RunScript("scripts/verify-age-proof.sh", [], environment);

        Assert.Equal(0, exit);
        Assert.Contains("matches its Sigsum proof", output, StringComparison.Ordinal);
        Assert.Contains("tampered copy is refused", output, StringComparison.Ordinal);
        Assert.DoesNotContain("FAIL", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_verifier_that_accepts_a_tampered_copy_fails_the_proof_check()
    {
        using var directory = new TemporaryDirectory();
        var bin = directory.CreateDirectory("bin");
        WriteFakeCurl(bin);
        var verifier = Path.Combine(bin, "sigsum-verify");
        File.WriteAllText(verifier, "#!/usr/bin/env bash\nexit 0\n");
        MakeExecutable(verifier);
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = bin + ":" + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty),
            ["TMPDIR"] = directory.Path,
            ["AGE_VERSION"] = "1.4.0",
            ["SIGSUM_VERIFY"] = verifier,
        };

        var (exit, _, error) = TestRepo.RunScript("scripts/verify-age-proof.sh", [], environment);

        Assert.NotEqual(0, exit);
        Assert.Contains("tampered", error, StringComparison.Ordinal);
        Assert.Contains("does not fail closed", error, StringComparison.Ordinal);
    }

    private static void WriteFakeCurl(string bin)
    {
        var curl = Path.Combine(bin, "curl");
        File.WriteAllText(
            curl,
            "#!/usr/bin/env bash\n"
            + "set -euo pipefail\n"
            + "out=\"\"\n"
            + "while [ \"$#\" -gt 0 ]; do\n"
            + "  if [ \"$1\" = \"-o\" ]; then out=$2; shift 2; else shift; fi\n"
            + "done\n"
            + "printf 'REAL' > \"$out\"\n");
        MakeExecutable(curl);
    }

    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void An_age_version_without_a_pinned_digest_is_refused()
    {
        using var directory = new TemporaryDirectory();
        var marker = Path.Combine(directory.Path, "command-ran");
        var environment = new Dictionary<string, string>
        {
            ["TMPDIR"] = directory.Path,
            ["AGE_VERSION"] = "9.9.9",
        };

        var (exit, _, error) = TestRepo.RunScript("scripts/with-age.sh", ["touch", marker], environment);

        Assert.NotEqual(0, exit);
        Assert.Contains("no pinned SHA-256 for age v9.9.9", error, StringComparison.Ordinal);
        Assert.False(File.Exists(marker), "the command ran for an age version with no pinned digest");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "rma-with-age-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string CreateDirectory(string name)
        {
            var path = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void WriteExecutable(string name, string content)
        {
            var path = System.IO.Path.Combine(Path, name);
            File.WriteAllText(path, content);
            TestRepo.MakeExecutable(path);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
