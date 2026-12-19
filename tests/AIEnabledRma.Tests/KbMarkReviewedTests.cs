using System.Security.Cryptography;
using System.Text;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Tools.DbAdmin;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// `DbAdmin kb-mark-reviewed` updates one article's review metadata and its reviewed-hash line in
/// one step, so the date a reviewer signed and the bytes the manifest pins cannot drift apart.
/// These tests use a temporary corpus and never touch the shipped knowledge base.
/// </summary>
public sealed class KbMarkReviewedTests
{
    private static readonly DateOnly ReviewedOn = new(2026, 12, 19);
    private static readonly DateOnly NextReviewOn = new(2027, 12, 19);

    [Fact]
    public void A_dry_run_plans_the_change_and_leaves_every_file_as_it_was()
    {
        using var corpus = TempCorpus.Create();

        var articleBefore = corpus.ReadArticle("connectivity/kb-0005-test.md");
        var manifestBefore = corpus.ReadManifest();

        var plan = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);

        Assert.True(plan.Succeeded, plan.Error);

        var change = plan.Change!;
        Assert.Equal("kb-0005", change.ArticleId);
        Assert.Equal("connectivity/kb-0005-test.md", change.RelativePath);
        Assert.True(change.ManifestExists);
        Assert.False(change.ManifestEntryAdded);
        Assert.Equal(articleBefore, corpus.ReadArticle("connectivity/kb-0005-test.md"));
        Assert.Equal(manifestBefore, corpus.ReadManifest());
        Assert.Contains(change.FieldChanges, line => line == "reviewed_by: old-owner -> new-reviewer");
        Assert.Contains(change.FieldChanges, line => line == "reviewed_at: 2026-09-29 -> 2026-12-19");
        Assert.Contains(change.FieldChanges, line => line == "next_review: 2027-09-29 -> 2027-12-19");
    }

    [Fact]
    public void Apply_updates_front_matter_and_manifest_and_the_loader_accepts_the_result()
    {
        using var corpus = TempCorpus.Create();

        var plan = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.True(plan.Succeeded, plan.Error);

        KbMarkReviewed.Apply(plan.Change!);

        var article = corpus.ReadArticle("connectivity/kb-0005-test.md");
        Assert.Contains("reviewed_by: new-reviewer", article);
        Assert.Contains("reviewed_at: 2026-12-19", article);
        Assert.Contains("next_review: 2027-12-19", article);
        Assert.Contains("owner: docs-team", article);
        Assert.Contains("Body line that must stay untouched.", article);
        Assert.DoesNotContain("\r", article);

        var hash = Hash(corpus.ReadArticleBytes("connectivity/kb-0005-test.md"));
        var manifest = corpus.ReadManifest();
        Assert.Contains($"{hash}  connectivity/kb-0005-test.md", manifest);
        Assert.Contains("# reviewed by docs-team", manifest);
        Assert.Contains(corpus.ManifestLineFor("display/kb-0006-test.md"), manifest);
        Assert.DoesNotContain("\r", manifest);

        var loader = new KnowledgeBaseLoader(
            NullLogger<KnowledgeBaseLoader>.Instance,
            Options.Create(new KnowledgeBaseOptions { RequireReview = true }));
        var loaded = loader.Load(corpus.Root);

        Assert.Empty(loaded.Errors);
        var loadedArticle = loaded.Articles.Single(item => item.Id == "kb-0005");
        Assert.Equal("new-reviewer", loadedArticle.ReviewedBy);
        Assert.Equal(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero), loadedArticle.ReviewedAt);
        Assert.Equal(new DateTimeOffset(2027, 12, 19, 0, 0, 0, TimeSpan.Zero), loadedArticle.NextReviewAt);
        Assert.Equal(hash, loadedArticle.ContentHash);
    }

    [Fact]
    public void Applying_the_same_mark_twice_is_idempotent()
    {
        using var corpus = TempCorpus.Create();

        var first = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.True(first.Succeeded, first.Error);
        KbMarkReviewed.Apply(first.Change!);

        var articleAfterFirst = corpus.ReadArticleBytes("connectivity/kb-0005-test.md");
        var manifestAfterFirst = corpus.ReadManifest();

        var second = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.True(second.Succeeded, second.Error);
        KbMarkReviewed.Apply(second.Change!);

        Assert.Equal(articleAfterFirst, corpus.ReadArticleBytes("connectivity/kb-0005-test.md"));
        Assert.Equal(manifestAfterFirst, corpus.ReadManifest());
        Assert.Contains(second.Change!.FieldChanges, line => line == "reviewed_by: new-reviewer -> new-reviewer");
    }

    [Fact]
    public void A_missing_manifest_line_is_added_and_other_lines_stay()
    {
        using var corpus = TempCorpus.Create();
        corpus.RemoveManifestLine("connectivity/kb-0005-test.md");
        var otherLine = corpus.ManifestLineFor("display/kb-0006-test.md");
        var manifestWithout = corpus.ReadManifest();

        var plan = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.True(plan.Succeeded, plan.Error);
        Assert.True(plan.Change!.ManifestEntryAdded);

        KbMarkReviewed.Apply(plan.Change!);

        var manifest = corpus.ReadManifest();
        Assert.StartsWith(manifestWithout, manifest, StringComparison.Ordinal);
        var hash = Hash(corpus.ReadArticleBytes("connectivity/kb-0005-test.md"));
        Assert.Contains($"{hash}  connectivity/kb-0005-test.md", manifest);
        Assert.Contains(otherLine, manifest);

        var loaded = new KnowledgeBaseLoader(
            NullLogger<KnowledgeBaseLoader>.Instance,
            Options.Create(new KnowledgeBaseOptions { RequireReview = true })).Load(corpus.Root);
        Assert.Empty(loaded.Errors);
    }

    [Fact]
    public void A_missing_manifest_is_created_with_the_article_line()
    {
        using var corpus = TempCorpus.Create();
        File.Delete(corpus.ManifestPath);

        var plan = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.True(plan.Succeeded, plan.Error);
        Assert.False(plan.Change!.ManifestExists);
        Assert.True(plan.Change.ManifestEntryAdded);

        KbMarkReviewed.Apply(plan.Change!);

        var hash = Hash(corpus.ReadArticleBytes("connectivity/kb-0005-test.md"));
        Assert.Equal($"{hash}  connectivity/kb-0005-test.md\n", corpus.ReadManifest());
    }

    [Fact]
    public void A_CRLF_article_keeps_its_line_endings()
    {
        using var corpus = TempCorpus.Create(lineEnding: "\r\n");

        var plan = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.True(plan.Succeeded, plan.Error);
        KbMarkReviewed.Apply(plan.Change!);

        var article = corpus.ReadArticle("connectivity/kb-0005-test.md");
        Assert.Contains("\r\n", article);
        Assert.DoesNotContain("\n", article.Replace("\r\n", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotContain("\r", corpus.ReadManifest());
    }

    [Fact]
    public void Invalid_requests_fail_with_a_reason()
    {
        using var corpus = TempCorpus.Create();

        var unknown = KbMarkReviewed.Plan(corpus.Root, "kb-9999", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.False(unknown.Succeeded);
        Assert.Contains("kb-9999", unknown.Error, StringComparison.Ordinal);

        var reversed = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", NextReviewOn, ReviewedOn);
        Assert.False(reversed.Succeeded);
        Assert.Contains("before the reviewed date", reversed.Error, StringComparison.Ordinal);

        var missingRoot = KbMarkReviewed.Plan(
            Path.Combine(corpus.Root, "not-here"), "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.False(missingRoot.Succeeded);
        Assert.Contains("not found", missingRoot.Error, StringComparison.Ordinal);

        File.WriteAllText(
            Path.Combine(corpus.Root, "display", "kb-0005-duplicate.md"),
            corpus.ReadArticle("connectivity/kb-0005-test.md"),
            new UTF8Encoding(false));

        var duplicate = KbMarkReviewed.Plan(corpus.Root, "kb-0005", "new-reviewer", ReviewedOn, NextReviewOn);
        Assert.False(duplicate.Succeeded);
        Assert.Contains("More than one article", duplicate.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_program_names_the_command_and_its_flags()
    {
        var program = File.ReadAllText(
                Path.Combine(RepositoryRoot(), "tools", "DbAdmin", "Program.cs"))
            .ReplaceLineEndings("\n");

        Assert.Contains("case \"kb-mark-reviewed\":", program, StringComparison.Ordinal);
        Assert.Contains("kb-mark-reviewed --id <article-id> --by <name>", program, StringComparison.Ordinal);
        Assert.Contains("--next-review", program, StringComparison.Ordinal);
        Assert.Contains("flag == \"--apply\"", program, StringComparison.Ordinal);
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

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

    private sealed class TempCorpus : IDisposable
    {
        private readonly string _lineEnding;

        private TempCorpus(string root, string lineEnding)
        {
            Root = root;
            _lineEnding = lineEnding;
        }

        public string Root { get; }

        public string ManifestPath => Path.Combine(Root, KnowledgeBaseLoader.ReviewedHashesFileName);

        public static TempCorpus Create(string lineEnding = "\n")
        {
            var root = Path.Combine(Path.GetTempPath(), "rma-kb-mark-review-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "connectivity"));
            Directory.CreateDirectory(Path.Combine(root, "display"));

            var corpus = new TempCorpus(root, lineEnding);
            corpus.WriteArticle(
                "connectivity/kb-0005-test.md",
                "kb-0005",
                "connectivity",
                "Bluetooth pairing fails or drops",
                "reviewed_by: old-owner");
            corpus.WriteArticle(
                "display/kb-0006-test.md",
                "kb-0006",
                "display",
                "Blank screen after power on",
                "reviewed_by: docs-team");

            var first = corpus.ManifestLineFor("connectivity/kb-0005-test.md");
            var second = corpus.ManifestLineFor("display/kb-0006-test.md");
            File.WriteAllText(
                corpus.ManifestPath,
                "# reviewed by docs-team\n" + first + "\n" + second + "\n",
                new UTF8Encoding(false));

            return corpus;
        }

        private void WriteArticle(string relativePath, string id, string category, string title, string reviewedByLine)
        {
            var reviewLines = "reviewed_at: 2026-09-29" + _lineEnding + "next_review: 2027-09-29";

            var text = string.Join(_lineEnding,
            [
                "---",
                $"id: {id}",
                $"title: {title}",
                $"category: {category}",
                "owner: docs-team",
                reviewedByLine,
                reviewLines,
                "product_scope: [\"*\"]",
                "keywords: [test]",
                "related: []",
                "---",
                string.Empty,
                $"# {title}",
                string.Empty,
                "Body line that must stay untouched.",
                string.Empty,
            ]);

            File.WriteAllText(Path.Combine(Root, relativePath), text, new UTF8Encoding(false));
        }

        public string ReadArticle(string relativePath) =>
            File.ReadAllText(Path.Combine(Root, relativePath));

        public byte[] ReadArticleBytes(string relativePath) =>
            File.ReadAllBytes(Path.Combine(Root, relativePath));

        public string ReadManifest() => File.ReadAllText(ManifestPath);

        public string ManifestLineFor(string relativePath)
        {
            var path = Path.Combine(Root, relativePath);
            return $"{Hash(File.ReadAllBytes(path))}  {relativePath}";
        }

        public void RemoveManifestLine(string relativePath)
        {
            var lines = File.ReadAllLines(ManifestPath)
                .Where(line => !line.EndsWith("  " + relativePath, StringComparison.Ordinal));
            File.WriteAllText(ManifestPath, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
