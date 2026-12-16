using System.Text.RegularExpressions;
using AIEnabledRma.Data;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Tools.DbAdmin;

/// <summary>
/// The questions the corpus could not answer, gathered by the word they share: which gap is worth an
/// article next.
/// </summary>
/// <remarks>
/// <c>DbAdmin refusals</c> already lists refused statements, most asked first, and that ranking is
/// right for one phrasing twelve people typed the same way. It is the wrong shape for the case that
/// actually grows a corpus: twelve people describing one undocumented fault in twelve different
/// sentences, each with a count of one. Read as a list, that is twelve entries at the bottom; read by
/// the words they share ("cradle", "amber", "second"), it is one gap, asked twelve times.
///
/// This is an index, not a clustering: every statement that mentions a word is counted under that
/// word, and a statement about two faults appears under both. That is deliberate. A clustering would
/// have to decide which statements belong together, and a wrong grouping reads as twelve quiet
/// entries; an index cannot hide a statement, only rank its words.
/// </remarks>
public sealed record GapTopic(string Word, int Statements, int Refusals, IReadOnlyList<string> Examples);

/// <summary>What one `gaps` run read: the ranked words, how many statements they were read from.</summary>
public sealed record KnowledgeGapDigest(
    IReadOnlyList<GapTopic> Topics,
    int Statements,
    DateTimeOffset Since);

/// <summary>What `DbAdmin gaps` prints, kept out of the top-level program so a test can pin it.</summary>
public static class KnowledgeGapReport
{
    /// <summary>Words one run lists when nobody names a bound.</summary>
    public const int DefaultTake = 15;

    /// <summary>The window one run reads when nobody names one.</summary>
    public const int DefaultDays = 90;

    /// <summary>
    /// Statements one run reads before it indexes. A corpus gap is evidence, not a census, and the
    /// bound keeps a year of refusals from turning the command into a full table read.
    /// </summary>
    public const int StatementCap = 500;

    /// <summary>How many statements are printed under one word, so one word cannot fill the report.</summary>
    private const int ExamplesPerTopic = 3;

    private const int WordWidth = 18;

    /// <summary>
    /// Words that say how a sentence is built rather than what it is about. Short and explicit on
    /// purpose: a long list would be a second copy of the tokeniser in the RAG host, and the two would
    /// drift. A word that is not here and is not a fault's own vocabulary ranks low by itself, which
    /// is the self-correcting half of the design.
    /// </summary>
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "but", "for", "with", "when", "what", "why", "how", "does", "did", "not",
        "this", "that", "these", "those", "there", "here", "have", "has", "had", "was", "were",
        "are", "is", "its", "it", "you", "your", "yours", "our", "ours", "can", "could", "would",
        "should", "will", "just", "still", "from", "into", "after", "before", "then", "than",
        "some", "any", "all", "one", "two", "out", "off", "too", "very", "get", "got", "arm",
        "keep", "keeps", "doing", "doesnt", "dont", "cant", "wont", "isnt", "about", "please",
    };

    public static async Task<KnowledgeGapDigest> ReadAsync(
        RmaDbContext db,
        DateTimeOffset since,
        int take,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);

        // Grouped by the statement, as the refusal report is: the same sentence typed by ten people
        // is one example asked ten times, not ten pieces of evidence.
        var rows = await db.TriageRefusals
            .Where(refusal => refusal.AtUtc >= since)
            .GroupBy(refusal => refusal.Statement)
            .Select(group => new { Statement = group.Key, Count = group.Count() })
            .OrderByDescending(row => row.Count)
            .ThenBy(row => row.Statement)
            .Take(StatementCap)
            .ToListAsync(cancellationToken);

        var topics = Index(rows.Select(row => (row.Statement, row.Count)).ToList(), take);

        return new KnowledgeGapDigest(topics, rows.Count, since);
    }

    /// <summary>
    /// The ranked words, read from statements and the number of times each was asked. Pure, so the
    /// ranking is tested without a database; the query above only supplies the shape.
    /// </summary>
    public static IReadOnlyList<GapTopic> Index(
        IReadOnlyList<(string Statement, int Count)> statements,
        int take)
    {
        ArgumentNullException.ThrowIfNull(statements);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);

        var words = new Dictionary<string, (int Statements, int Refusals, List<(string Statement, int Count)> Examples)>(
            StringComparer.Ordinal);

        foreach (var (statement, count) in statements)
        {
            if (count < 1)
            {
                continue;
            }

            // Distinct within one statement: a sentence that says "cradle" three times is one
            // statement about a cradle, and counting it three times would let a long sentence
            // outrank a gap twelve people reported.
            foreach (var word in Words(statement).Distinct(StringComparer.Ordinal))
            {
                if (!words.TryGetValue(word, out var entry))
                {
                    entry = (0, 0, new List<(string Statement, int Count)>());
                }

                entry.Examples.Add((statement, count));
                words[word] = (entry.Statements + 1, entry.Refusals + count, entry.Examples);
            }
        }

        return words
            .Select(pair => new GapTopic(
                pair.Key,
                pair.Value.Statements,
                pair.Value.Refusals,
                pair.Value.Examples
                    .OrderByDescending(example => example.Count)
                    .ThenBy(example => example.Statement, StringComparer.Ordinal)
                    .Take(ExamplesPerTopic)
                    .Select(example => example.Statement)
                    .ToList()))
            // The most statements first, then the most refusals, then the word: the last key makes the
            // order the same on two runs over the same rows, so a diff of two reports is the change.
            .OrderByDescending(topic => topic.Statements)
            .ThenByDescending(topic => topic.Refusals)
            .ThenBy(topic => topic.Word, StringComparer.Ordinal)
            .Take(take)
            .ToList();
    }

    /// <summary>The content words of one statement, lower-cased, with the stop words and one-character noise gone.</summary>
    public static IEnumerable<string> Words(string statement)
    {
        foreach (Match match in Regex.Matches(statement ?? string.Empty, @"[\p{L}\p{N}]+"))
        {
            var word = match.Value.ToLowerInvariant();

            if (word.Length >= 3 && !StopWords.Contains(word) && !word.All(char.IsDigit))
            {
                yield return word;
            }
        }
    }

    public static IReadOnlyList<string> Format(KnowledgeGapDigest digest, bool summaryOnly = false)
    {
        ArgumentNullException.ThrowIfNull(digest);

        var lines = new List<string>
        {
            $"Gaps in the corpus since {digest.Since:yyyy-MM-dd} (most statements first):",
            string.Empty,
        };

        if (digest.Topics.Count == 0)
        {
            lines.Add("  (none)");
            return lines;
        }

        foreach (var topic in digest.Topics)
        {
            lines.Add(
                $"  {topic.Statements,3} statement(s)  {topic.Refusals,3} refusal(s)  {Fit(topic.Word, WordWidth)}");

            if (summaryOnly)
            {
                continue;
            }

            foreach (var example in topic.Examples)
            {
                lines.Add($"        {Fit(example, 96)}");
            }
        }

        return lines;
    }

    public static string Summary(KnowledgeGapDigest digest)
    {
        ArgumentNullException.ThrowIfNull(digest);

        if (digest.Statements == 0)
        {
            return $"Nothing was refused in this window, so there is no gap to read since {digest.Since:yyyy-MM-dd}.";
        }

        return $"{digest.Statements} refused statement(s) since {digest.Since:yyyy-MM-dd}, "
            + $"read as {digest.Topics.Count} word(s). Write the article the first entry names, then the next.";
    }

    private static string Fit(string value, int width)
    {
        var single = value.ReplaceLineEndings(" ").Trim();

        return single.Length <= width ? single : string.Concat(single.AsSpan(0, width - 1), "…");
    }
}
