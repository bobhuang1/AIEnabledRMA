using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Privacy;
using AIEnabledRma.Rag.Knowledge;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// The corpus under <c>knowledge-base/</c> is hand-written, reviewed, and then read into a prompt.
/// The loader reports what it refuses, but nothing obliged anyone to look at those reports before
/// a deployment: an article with a broken front-matter block, or a paragraph written at the model
/// rather than the reader, would load as a slightly smaller or slightly different corpus and the
/// assistant would answer from it anyway.
/// </summary>
/// <remarks>
/// So the real directory is loaded here rather than a fixture. This is the test that fails in a
/// pull request that adds an article the loader cannot read, or one whose text the sanitiser has
/// to neutralise, instead of the failure surfacing as a citation that quietly stops appearing.
/// </remarks>
public sealed class ShippedKnowledgeBaseTests
{
    [Fact]
    public void Every_shipped_article_loads_with_no_errors_and_nothing_neutralised()
    {
        var root = KnowledgeBaseDirectory();

        // Loaded with the provenance rule on, so this also covers the reviewed hashes in
        // REVIEWED.sha256: an article edited without a re-review fails here even though the
        // loader would accept it in Development.
        var loader = new KnowledgeBaseLoader(
            NullLogger<KnowledgeBaseLoader>.Instance,
            Options.Create(new KnowledgeBaseOptions { RequireReview = true }));

        var result = loader.Load(root);

        // One message carrying every reason, because a corpus that drops two articles usually has
        // one cause and the first error alone is enough to send the author to the wrong file.
        Assert.True(
            result.Errors.Count == 0,
            $"the shipped corpus reported {result.Errors.Count} load error(s):{Environment.NewLine}"
            + string.Join(Environment.NewLine, result.Errors));

        // An empty corpus would also report no errors, and would leave every retrieval answer
        // uncited rather than obviously broken, so the article count is part of the assertion.
        Assert.NotEmpty(result.Articles);

        var neutralised = result.Articles
            .Where(a => a.InstructionLikeCount > 0)
            .Select(a => $"{a.Id} in {a.SourcePath}: {a.InstructionLikeCount} line(s)")
            .ToList();

        Assert.True(
            neutralised.Count == 0,
            "the sanitiser neutralised text in the shipped corpus, which means an article is "
            + "addressing the model rather than the reader:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, neutralised));

        // The count is a summary; the placeholder is what actually reaches the prompt. Checking
        // both means a future change to the counting cannot make a neutralised line invisible.
        Assert.DoesNotContain(
            result.Articles,
            a => a.Body.Contains(ArticleSanitizer.NeutralisedLine, StringComparison.Ordinal)
                 || a.Title.Contains(ArticleSanitizer.NeutralisedLine, StringComparison.Ordinal));
    }

    /// <summary>
    /// The redactor's name pass reads prose as though a person had typed it, while the corpus is
    /// written in the vocabulary of a product manual: capitalised product words, and sentences that
    /// open "This is…". It is measured over the shipped articles here, because a redaction in this
    /// corpus is invisible everywhere else — the article still loads, its hash still matches, and
    /// the sentence the author wrote is replaced by a placeholder in every prompt built from it.
    /// The title is measured beside the body: the prompt carries it on its own <c>TITLE:</c> line, so a
    /// name there reaches the model exactly as a name in the snippet does.
    /// </summary>
    /// <remarks>
    /// The two controls are what make the rest worth reading. A redactor that matched nothing would
    /// leave every article unchanged, so one sentence that must change is asserted to change; and a
    /// loop that never passed a title through the redactor would be equally green, so one real
    /// article's title is mutated with an honourific and has to be reported against <c>TITLE:</c>.
    /// When an added article legitimately names a person, the failure names the article and the part,
    /// so the answer is to review what the placeholder costs there rather than widen the assertion.
    /// </remarks>
    [Fact]
    public void The_redactor_leaves_the_shipped_articles_as_they_are_written()
    {
        var root = KnowledgeBaseDirectory();

        var loader = new KnowledgeBaseLoader(
            NullLogger<KnowledgeBaseLoader>.Instance,
            Options.Create(new KnowledgeBaseOptions { RequireReview = true }));

        var result = loader.Load(root);
        Assert.NotEmpty(result.Articles);

        var redactor = new PiiRedactor();
        var changed = new List<string>();

        // The mutation this fact is measured against: one real article, with an honourific in its
        // title, travelling through the same loop as the corpus. A loop that stopped redacting
        // titles would leave the list below empty, and the assertion would pass for the wrong reason.
        var probe = result.Articles[0] with { Title = "Mr Harrison on " + result.Articles[0].Title };

        foreach (var article in result.Articles.Append(probe))
        {
            // One session per article, because the pipeline begins one per request and a shared
            // session would make the placeholders' numbers depend on the order the corpus is read.
            var session = redactor.BeginSession();

            // Both halves of what the prompt carries: the title is its own TITLE: line and the body
            // is the snippet, and a name in either one reaches the model.
            RecordChange(changed, article, "TITLE", article.Title, session.Redact(article.Title));
            RecordChange(changed, article, "body", article.Body, session.Redact(article.Body));
        }

        Assert.True(
            changed.Count == 1,
            "the corpus has to come back as it was written, and the mutated title has to be the one "
            + "change, reported against TITLE:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, changed));

        Assert.Contains($"{probe.Id} (", changed[0], StringComparison.Ordinal);
        Assert.Contains("TITLE: NAME=1", changed[0], StringComparison.Ordinal);

        // The control: the same redactor, on a sentence shaped like the ones the pass exists for.
        var control = redactor
            .BeginSession()
            .Redact("This is Marcus Webb, my email is marcus@example.com.");

        Assert.DoesNotContain("Marcus", control.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("marcus@example.com", control.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Records one line naming the article, which part of it changed, and the counts by kind — never
    /// the replaced values, which is the same rule the redactor's own logging follows.
    /// </summary>
    private static void RecordChange(
        ICollection<string> changed,
        KnowledgeArticle article,
        string part,
        string original,
        PiiRedactionResult redacted)
    {
        if (string.Equals(redacted.Text, original, StringComparison.Ordinal))
        {
            return;
        }

        changed.Add(
            $"{article.Id} ({article.SourcePath}) {part}: "
            + string.Join(
                ", ",
                redacted.Counts
                    .OrderBy(count => count.Key, StringComparer.Ordinal)
                    .Select(count => $"{count.Key}={count.Value}")));
    }

    /// <summary>
    /// Walks up from the test binary to the repository root, because the suite can be launched from
    /// a shell, an IDE, or CI and none of those share a working directory. The directory is
    /// asserted to exist rather than silently loading nothing if the corpus is ever moved.
    /// </summary>
    /// <remarks>
    /// The walk cannot stop at the first directory holding a <c>knowledge-base</c> folder: the RAG
    /// and Web projects copy the corpus into their build output, so the test binary sits next to a
    /// copy that is only as fresh as the last build. The root is the directory that also holds the
    /// solution, which means this reads the files under review.
    /// </remarks>
    private static string KnowledgeBaseDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !(Directory.Exists(Path.Combine(directory.FullName, "knowledge-base"))
                    && File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx"))))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return Path.Combine(directory!.FullName, "knowledge-base");
    }
}
