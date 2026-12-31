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

    [Fact]
    public void A_text_file_git_reads_as_binary_is_reported_by_its_suffix()
    {
        var directory = Directory.CreateTempSubdirectory("rma-line-endings-binary-");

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
            File.WriteAllBytes(Path.Combine(root, "notes.md"), [(byte)'o', (byte)'n', (byte)'e', (byte)0, (byte)'t', (byte)'w', (byte)'o', (byte)10]);

            RunGit(root, "add", "-A");
            RunGit(root, "update-index", "--chmod=+x", "scripts/check-line-endings.sh");

            var (exit, _, error) = TestRepo.RunScript(
                "scripts/check-line-endings.sh",
                [],
                workingDirectory: root);

            // A markdown file git reads as binary reports -text instead of its endings, so the
            // ending rules cannot see it; the suffix rule names it instead.
            Assert.Equal(1, exit);
            Assert.Contains("notes.md is a text file git reads as binary", error, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_pinned_file_with_a_crlf_or_binary_working_copy_is_reported()
    {
        var directory = Directory.CreateTempSubdirectory("rma-line-endings-pinned-");

        try
        {
            var root = directory.FullName.Replace('\\', '/');

            RunGit(root, "init", "-q");
            RunGit(root, "config", "core.autocrlf", "false");
            RunGit(root, "config", "user.email", "test@example.invalid");
            RunGit(root, "config", "user.name", "Line Endings Test");

            Directory.CreateDirectory(Path.Combine(root, "scripts"));
            File.WriteAllText(Path.Combine(root, "scripts", "check-line-endings.sh"), TestRepo.Script("check-line-endings.sh"));
            File.WriteAllText(Path.Combine(root, ".gitattributes"), "pinned.txt text eol=lf\n");
            File.WriteAllText(Path.Combine(root, "pinned.txt"), "one\ntwo\n");
            RunGit(root, "add", "-A");
            RunGit(root, "update-index", "--chmod=+x", "scripts/check-line-endings.sh");

            var (cleanExit, cleanOutput, cleanError) = TestRepo.RunScript("scripts/check-line-endings.sh", [], workingDirectory: root);
            Assert.True(cleanExit == 0, $"{cleanOutput}\n{cleanError}");

            // The index keeps LF (i/lf) while this checkout writes CRLF: the Windows branch.
            File.WriteAllText(Path.Combine(root, "pinned.txt"), "one\r\ntwo\r\n");
            var (crlfExit, _, crlfError) = TestRepo.RunScript("scripts/check-line-endings.sh", [], workingDirectory: root);
            Assert.Equal(1, crlfExit);
            Assert.Contains("pinned.txt is pinned to LF but its working tree copy is crlf", crlfError, StringComparison.Ordinal);

            // A working copy git reads as binary while the index is text (w/-text with i/lf).
            File.WriteAllText(Path.Combine(root, "pinned.txt"), "one\0two\n");
            var (binExit, _, binError) = TestRepo.RunScript("scripts/check-line-endings.sh", [], workingDirectory: root);
            Assert.Equal(1, binExit);
            Assert.Contains("pinned.txt is pinned to LF but git reads it as binary", binError, StringComparison.Ordinal);

            // A pinned file whose index copy is also binary (i/-text and w/-text) must report too:
            // the old rule skipped it because the index was binary as well.
            RunGit(root, "add", "-A");
            var (indexedExit, _, indexedError) = TestRepo.RunScript("scripts/check-line-endings.sh", [], workingDirectory: root);
            Assert.Equal(1, indexedExit);
            Assert.Contains("pinned.txt is pinned to LF but git reads it as binary", indexedError, StringComparison.Ordinal);

            // A binary index with a clean LF working copy (i/-text and w/lf) must report too: the
            // suffix rule skips pinned files, so only the pinned rule can name it.
            File.WriteAllText(Path.Combine(root, "pinned.txt"), "one\ntwo\n");
            var (indexOnlyExit, _, indexOnlyError) = TestRepo.RunScript("scripts/check-line-endings.sh", [], workingDirectory: root);
            Assert.Equal(1, indexOnlyExit);
            Assert.Contains("pinned.txt is pinned to LF but git reads it as binary", indexOnlyError, StringComparison.Ordinal);

            // Staging the clean copy replaces the binary index entry and the file passes. The
            // script mode is restored in the index because git add reads the throwaway checkout's
            // file mode.
            RunGit(root, "add", "-A");
            RunGit(root, "update-index", "--chmod=+x", "scripts/check-line-endings.sh");
            var (fixedExit, fixedOutput, fixedError) = TestRepo.RunScript("scripts/check-line-endings.sh", [], workingDirectory: root);
            Assert.True(fixedExit == 0, $"{fixedOutput}\n{fixedError}");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_line_ending_check_runs_in_ci_and_the_local_suite_gate()
    {
        var workflow = TestRepo.RepositoryText(".github", "workflows", "ci.yml");
        var verify = TestRepo.Script("verify-all.sh");

        Assert.Contains("./scripts/check-line-endings.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("./scripts/check-line-endings.sh", verify, StringComparison.Ordinal);
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var (exit, output, error) = TestRepo.RunCommand("git", arguments, workingDirectory);

        Assert.True(exit == 0, $"git {string.Join(' ', arguments)} failed: {output}\n{error}");
    }
}
