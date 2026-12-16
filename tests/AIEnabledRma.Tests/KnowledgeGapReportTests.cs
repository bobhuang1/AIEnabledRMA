using AIEnabledRma.Tools.DbAdmin;

namespace AIEnabledRma.Tests;

/// <summary>
/// The gap report is how a refusal becomes an article, so its ranking is pinned where it is computed:
/// one statement per entry, words shared across statements first, and an order that two runs over the
/// same rows agree on.
/// </summary>
/// <remarks>
/// The failure this guards is subtle. A ranking that groups by the whole sentence puts twelve
/// phrasings of one undocumented fault at the bottom, each with a count of one, which reads as twelve
/// quiet refusals rather than one gap. Nothing errors, and the corpus stays as it was.
/// </remarks>
public sealed class KnowledgeGapReportTests
{
    [Fact]
    public void Twelve_phrasings_of_one_fault_rank_above_one_odd_question()
    {
        var rows = new List<(string, int)>
        {
            ("the cradle shows amber with a second unit in it", 1),
            ("second unit in the cradle stays amber", 1),
            ("cradle amber when I put the second in", 1),
            ("amber light on the cradle second unit", 1),
            ("what is your invoice address in oslo", 4),
        };

        var topics = KnowledgeGapReport.Index(rows, take: 3);

        // "cradle" is in four statements and "amber" in four: the shared word is the gap. The invoice
        // question was asked more often but says nothing another refusal shares.
        Assert.Equal("amber", topics[0].Word);
        Assert.Equal(4, topics[0].Statements);
        Assert.Equal(4, topics[0].Refusals);

        Assert.Contains("cradle", topics.Select(topic => topic.Word));
    }

    [Fact]
    public void A_word_typed_twice_in_one_sentence_is_one_statement()
    {
        var rows = new List<(string, int)>
        {
            ("the cradle cradle cradle is dead", 1),
            ("the dock is dead", 1),
        };

        var topics = KnowledgeGapReport.Index(rows, take: 10);
        var cradle = topics.Single(topic => topic.Word == "cradle");

        // Counted once, because one sentence is one piece of evidence however often it repeats a
        // word; otherwise a long paste would outrank a gap twelve people reported.
        Assert.Equal(1, cradle.Statements);
        Assert.Equal(1, cradle.Refusals);
    }

    [Fact]
    public void Stop_words_and_numbers_are_not_gaps()
    {
        var rows = new List<(string, int)> { ("the unit does not turn on 2 times a day", 3) };

        var words = KnowledgeGapReport.Words(rows[0].Item1).ToArray();

        Assert.DoesNotContain("the", words);
        Assert.DoesNotContain("does", words);
        Assert.DoesNotContain("not", words);
        Assert.DoesNotContain("2", words);

        // What is left is the product vocabulary, which is what an article is written about.
        Assert.Contains("unit", words);
        Assert.Contains("turn", words);
    }

    [Fact]
    public void The_same_rows_give_the_same_order()
    {
        var rows = new List<(string, int)>
        {
            ("cradle amber", 1),
            ("amber cradle", 1),
            ("dock dead", 1),
        };

        var first = KnowledgeGapReport.Index(rows, take: 10);
        var second = KnowledgeGapReport.Index([.. rows], take: 10);

        Assert.Equal(
            first.Select(topic => topic.Word),
            second.Select(topic => topic.Word));

        // The word is the last key, so two words with the same counts cannot swap between runs: a
        // report whose order changed without its rows changing is a diff a reviewer cannot read.
        // "amber" and "cradle" both appear in two statements with one refusal each, and the word
        // order decides between them.
        Assert.Equal(["amber", "cradle", "dead", "dock"], first.Select(topic => topic.Word));
    }

    [Fact]
    public void An_empty_window_says_so_instead_of_printing_a_heading()
    {
        var digest = new KnowledgeGapDigest([], 0, new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));

        Assert.Contains(KnowledgeGapReport.Format(digest), line => line.Contains("(none)", StringComparison.Ordinal));
        Assert.Contains("no gap to read", KnowledgeGapReport.Summary(digest), StringComparison.Ordinal);
    }

    [Fact]
    public void A_summary_report_lists_the_topics_without_the_example_lines()
    {
        var digest = new KnowledgeGapDigest(
            [new GapTopic("cradle", 4, 4, ["the cradle shows amber with a second unit in it"])],
            4,
            new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));

        var full = KnowledgeGapReport.Format(digest);
        var summary = KnowledgeGapReport.Format(digest, summaryOnly: true);

        Assert.Contains(summary, line => line.Contains("cradle", StringComparison.Ordinal));
        Assert.Contains(full, line => line.Contains("the cradle shows amber with a second unit in it", StringComparison.Ordinal));
        Assert.DoesNotContain(summary, line => line.Contains("the cradle shows amber with a second unit in it", StringComparison.Ordinal));
        Assert.Contains("4 refused statement", KnowledgeGapReport.Summary(digest), StringComparison.Ordinal);
    }

    [Fact]
    public void The_program_names_the_command_and_its_flags()
    {
        var program = File.ReadAllText(
                Path.Combine(RepositoryRoot(), "tools", "DbAdmin", "Program.cs"))
            .ReplaceLineEndings("\n");

        // A command nobody can find is a command nobody runs: the usage line is what an operator
        // reads after one typo.
        Assert.Contains("gaps [--days <n>] [--take <n>] [--summary]", program, StringComparison.Ordinal);
        Assert.Contains("flag == \"--summary\"", program, StringComparison.Ordinal);
        Assert.Contains("case \"gaps\":", program, StringComparison.Ordinal);
    }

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
