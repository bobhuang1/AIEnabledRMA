namespace AIEnabledRma.Tests;

/// <summary>
/// A CRLF script is a syntax error on the Linux runners, a CRLF article changes the hash the corpus
/// manifest records, and a script that is not executable in the index fails the documented command
/// with "Permission denied". None of the three shows up on a Windows checkout that made the edit, so
/// the check runs here against a small throwaway repository. `scripts/verify-all.sh suite` runs the
/// same script on the real checkout, where the index holds the modes and endings.
/// </summary>
public sealed class LineEndingCheckTests
{
    [Fact]
    public void A_crlf_script_a_mixed_file_and_a_non_executable_script_are_each_reported()
    {
        var directory = Directory.CreateTempSubdirectory("rma-line-endings-");

        try
        {
            var root = directory.FullName.Replace('\\', '/');

            RunGit(root, "init", "-q");
            RunGit(root, "config", "core.autocrlf", "false");
            RunGit(root, "config", "user.email", "test@example.invalid");
            RunGit(root, "config", "user.name", "Line Endings Test");

            Directory.CreateDirectory(Path.Combine(root, "scripts"));

            File.WriteAllText(
                Path.Combine(root, "scripts", "check-line-endings.sh"),
                TestRepo.Script("check-line-endings.sh"));
            File.WriteAllText(
                Path.Combine(root, "scripts", "crlf.sh"),
                "#!/usr/bin/env bash\r\necho hi\r\n");
            File.WriteAllText(
                Path.Combine(root, "mixed.md"),
                "one\r\ntwo\n");
            File.WriteAllText(
                Path.Combine(root, "scripts", "not-exec.sh"),
                "#!/usr/bin/env bash\necho ok\n");

            RunGit(root, "add", "-A");
            RunGit(root, "update-index", "--chmod=+x", "scripts/check-line-endings.sh", "scripts/crlf.sh");

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/check-line-endings.sh",
                [],
                workingDirectory: root);

            Assert.Equal(1, exit);
            Assert.Contains("scripts/crlf.sh", error, StringComparison.Ordinal);
            Assert.Contains("mixed.md", error, StringComparison.Ordinal);
            Assert.Contains("scripts/not-exec.sh", error, StringComparison.Ordinal);
            Assert.Contains("100755", error, StringComparison.Ordinal);
            Assert.DoesNotContain("scripts/check-line-endings.sh ", error, StringComparison.Ordinal);

            // Make every entry correct and the same repository passes, so the failures above are the
            // violations and not an artefact of the throwaway checkout.
            File.WriteAllText(Path.Combine(root, "scripts", "crlf.sh"), "#!/usr/bin/env bash\necho hi\n");
            File.WriteAllText(Path.Combine(root, "mixed.md"), "one\ntwo\n");
            RunGit(root, "add", "-A");
            RunGit(root, "update-index", "--chmod=+x", "scripts/check-line-endings.sh", "scripts/crlf.sh", "scripts/not-exec.sh");

            var (cleanExit, cleanOutput, cleanError) = TestRepo.RunScript(
                "scripts/check-line-endings.sh",
                [],
                workingDirectory: root);

            Assert.True(cleanExit == 0, $"{cleanOutput}\n{cleanError}");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var (exit, output, error) = TestRepo.RunCommand("git", arguments, workingDirectory);

        Assert.True(exit == 0, $"git {string.Join(' ', arguments)} failed: {output}\n{error}");
    }
}
