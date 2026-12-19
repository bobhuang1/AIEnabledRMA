using AIEnabledRma.Data;
using AIEnabledRma.Domain.Operations;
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
/// The ranking and formatting live in <see cref="TriageGapIndex"/> so the operator dashboard reads
/// the same report; this type keeps the command's public shape for its callers and tests.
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
    public const int DefaultTake = TriageGapIndex.DefaultTake;

    /// <summary>The window one run reads when nobody names one.</summary>
    public const int DefaultDays = TriageGapIndex.DefaultDays;

    /// <summary>
    /// Statements one run reads before it indexes. A corpus gap is evidence, not a census, and the
    /// bound keeps a year of refusals from turning the command into a full table read.
    /// </summary>
    public const int StatementCap = TriageGapIndex.StatementCap;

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
        int take) =>
        TriageGapIndex.Index(statements, take)
            .Select(topic => new GapTopic(topic.Word, topic.Statements, topic.Refusals, topic.Examples))
            .ToList();

    /// <summary>The content words of one statement, lower-cased, with the stop words and one-character noise gone.</summary>
    public static IEnumerable<string> Words(string statement) => TriageGapIndex.Words(statement);

    public static IReadOnlyList<string> Format(KnowledgeGapDigest digest, bool summaryOnly = false) =>
        TriageGapIndex.Format(ToDomain(digest), summaryOnly);

    public static string Summary(KnowledgeGapDigest digest) => TriageGapIndex.Summary(ToDomain(digest));

    private static TriageGapDigest ToDomain(KnowledgeGapDigest digest)
    {
        ArgumentNullException.ThrowIfNull(digest);

        return new TriageGapDigest(
            digest.Topics
                .Select(topic => new TriageGapTopic(topic.Word, topic.Statements, topic.Refusals, topic.Examples))
                .ToList(),
            digest.Statements,
            digest.Since);
    }
}
