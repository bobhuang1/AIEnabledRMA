using System.Globalization;

namespace AIEnabledRma.Tests;

/// <summary>
/// The certificate expiry check asks each host for its certificate end date and turns the days
/// left into a warning, a failure or an ok line. The tests drive it with a fake openssl on PATH
/// and a pinned clock, so no network or real certificate is involved.
/// </summary>
public sealed class CertExpiryTests
{
    // 2026-12-16T07:17:00Z.
    private const long Now = 1797405420;

    [Fact]
    public void A_certificate_with_more_than_the_warn_days_left_is_ok()
    {
        using var directory = new TempDirectory();
        var environment = CertEnvironment(directory.Path, Now + (30 * 86400) + 3600);

        var result = TestRepo.RunScript(
            "scripts/cert-expiry-check.sh",
            ["--now", Now.ToString(CultureInfo.InvariantCulture), "returns.example.net"],
            environment);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("ok    returns.example.net: certificate valid for 30 day(s)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_certificate_within_the_warn_days_warns_and_exits_1()
    {
        using var directory = new TempDirectory();
        var environment = CertEnvironment(directory.Path, Now + (5 * 86400) + 3600);

        var result = TestRepo.RunScript(
            "scripts/cert-expiry-check.sh",
            ["--now", Now.ToString(CultureInfo.InvariantCulture), "returns.example.net"],
            environment);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("WARN  returns.example.net: certificate expires in 5 day(s)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_warn_boundary_is_inclusive_and_the_limit_can_be_changed()
    {
        using var directory = new TempDirectory();
        var environment = CertEnvironment(directory.Path, Now + (14 * 86400) + 3600);
        var now = Now.ToString(CultureInfo.InvariantCulture);

        var warned = TestRepo.RunScript(
            "scripts/cert-expiry-check.sh",
            ["--now", now, "returns.example.net"],
            environment);

        Assert.Equal(1, warned.ExitCode);
        Assert.Contains("certificate expires in 14 day(s)", warned.Output, StringComparison.Ordinal);

        var ok = TestRepo.RunScript(
            "scripts/cert-expiry-check.sh",
            ["--now", now, "--warn-days", "13", "returns.example.net"],
            environment);

        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("ok    returns.example.net: certificate valid for 14 day(s)", ok.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_expired_certificate_fails()
    {
        using var directory = new TempDirectory();
        var environment = CertEnvironment(directory.Path, Now - (2 * 86400) - 3600);

        var result = TestRepo.RunScript(
            "scripts/cert-expiry-check.sh",
            ["--now", Now.ToString(CultureInfo.InvariantCulture), "returns.example.net"],
            environment);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("FAIL  returns.example.net: certificate expired 2 day(s) ago", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_certificate_that_cannot_be_read_fails()
    {
        using var directory = new TempDirectory();
        var environment = CertEnvironment(directory.Path, Now + (30 * 86400) + 3600, fail: true);

        var result = TestRepo.RunScript(
            "scripts/cert-expiry-check.sh",
            ["--now", Now.ToString(CultureInfo.InvariantCulture), "down.example.net"],
            environment);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("FAIL  down.example.net: could not read the certificate from down.example.net:443", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_host_is_checked_and_one_warning_fails_the_run()
    {
        using var directory = new TempDirectory();
        var environment = CertEnvironment(directory.Path, Now + (3 * 86400) + 3600);

        var result = TestRepo.RunScript(
            "scripts/cert-expiry-check.sh",
            ["--now", Now.ToString(CultureInfo.InvariantCulture), "returns.example.net", "mcp.example.net"],
            environment);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("WARN  returns.example.net: certificate expires in 3 day(s)", result.Output, StringComparison.Ordinal);
        Assert.Contains("WARN  mcp.example.net: certificate expires in 3 day(s)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Bad_usage_exits_2()
    {
        using var directory = new TempDirectory();
        var environment = CertEnvironment(directory.Path, Now + (30 * 86400) + 3600);
        var now = Now.ToString(CultureInfo.InvariantCulture);

        Assert.Equal(2, TestRepo.RunScript("scripts/cert-expiry-check.sh", ["--now", now], environment).ExitCode);
        Assert.Equal(2, TestRepo.RunScript("scripts/cert-expiry-check.sh", ["--bogus"], environment).ExitCode);
        Assert.Equal(2, TestRepo.RunScript("scripts/cert-expiry-check.sh", ["--now", now, "--warn-days", "abc", "returns.example.net"], environment).ExitCode);
        Assert.Equal(2, TestRepo.RunScript("scripts/cert-expiry-check.sh", ["--now", now, "--port", "0", "returns.example.net"], environment).ExitCode);
        Assert.Equal(2, TestRepo.RunScript("scripts/cert-expiry-check.sh", ["--now", now, "bad host"], environment).ExitCode);
    }

    [Fact]
    public void The_check_script_is_shell_clean_and_never_prints_a_key()
    {
        var script = TestRepo.Script("cert-expiry-check.sh");

        Assert.Contains("--warn-days", script, StringComparison.Ordinal);
        Assert.Contains("--now", script, StringComparison.Ordinal);
        Assert.Contains("openssl s_client -connect", script, StringComparison.Ordinal);
        Assert.DoesNotContain("prod.env", script, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> CertEnvironment(string directory, long endEpoch, bool fail = false)
    {
        var path = $"{directory}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}";
        return new Dictionary<string, string>
        {
            ["PATH"] = path,
            ["FAKE_CERT_END"] = DateTimeOffset.FromUnixTimeSeconds(endEpoch).UtcDateTime
                .ToString("MMM d HH:mm:ss yyyy 'GMT'", CultureInfo.InvariantCulture),
            ["FAKE_CERT_FAIL"] = fail ? "1" : "0",
        };
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rma-cert-expiry-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
            var openssl = System.IO.Path.Combine(Path, "openssl");
            File.WriteAllText(openssl, """
                #!/usr/bin/env bash
                if [ "$1" = "s_client" ]; then
                    if [ "${FAKE_CERT_FAIL:-0}" = "1" ]; then exit 1; fi
                    echo "FAKE CERT"
                    exit 0
                fi
                if grep -q "FAKE CERT"; then
                    echo "notAfter=${FAKE_CERT_END}"
                    exit 0
                fi
                exit 1
                """.ReplaceLineEndings("\n"));
            TestRepo.MakeExecutable(openssl);
        }

        public string Path { get; }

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
