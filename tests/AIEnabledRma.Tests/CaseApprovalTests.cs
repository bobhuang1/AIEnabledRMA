using System.Runtime.CompilerServices;
using AIEnabledRma.Domain.Cases;
using AIEnabledRma.Domain.Knowledge;
using AIEnabledRma.Rag;
using AIEnabledRma.Rag.Cases;
using AIEnabledRma.Rag.Store;
using Npgsql;

namespace AIEnabledRma.Tests;

/// <summary>
/// The approval step in front of the case store: a prepared case enters only when a person names its
/// opaque key, and a quarantined or unknown key never turns into a document.
/// </summary>
public sealed class CaseApprovalTests
{
    private static readonly DateOnly Today = new(2026, 11, 20);

    [Fact]
    public void Approving_a_subset_marks_the_other_prepared_cases_awaiting_approval()
    {
        var (reports, ready) = PrepareFixture();
        var approvedKey = ready.Keys.OrderBy(key => key, StringComparer.Ordinal).First();

        var result = CaseIngestionPipeline.ApplyApprovals(reports, ready, [approvedKey]);

        Assert.Equal([approvedKey], result.Approved.Keys);
        Assert.Equal(1, result.ReportCount(CaseOutcomes.Prepared));
        Assert.Equal(3, result.ReportCount(CaseOutcomes.AwaitingApproval));
        Assert.Equal(1, result.ReportCount(CaseOutcomes.NotEligible));
        Assert.Equal(1, result.ReportCount(CaseOutcomes.Quarantined));
        Assert.Equal(3, result.AwaitingApproval);
        Assert.Equal(0, result.UnknownApprovalKeys);
        Assert.All(
            result.Reports.Where(r => r.Outcome == CaseOutcomes.AwaitingApproval),
            report => Assert.DoesNotContain(report.CaseKey, result.Approved.Keys));
    }

    [Fact]
    public void Approving_a_quarantined_or_unknown_key_indexes_nothing_and_counts_it()
    {
        var (reports, ready) = PrepareFixture();
        var quarantinedKey = reports.Single(r => r.Outcome == CaseOutcomes.Quarantined).CaseKey;

        var result = CaseIngestionPipeline.ApplyApprovals(reports, ready, [quarantinedKey, "case-does-not-exist"]);

        Assert.Empty(result.Approved);
        Assert.Equal(4, result.AwaitingApproval);
        Assert.Equal(2, result.UnknownApprovalKeys);
        Assert.Equal(CaseOutcomes.Quarantined, result.Reports.Single(r => r.CaseKey == quarantinedKey).Outcome);
        Assert.DoesNotContain(result.Reports, r => r.Outcome == CaseOutcomes.Prepared);
    }

    [Fact]
    public void Duplicate_blank_and_padded_approval_keys_are_counted_once()
    {
        var (reports, ready) = PrepareFixture();
        var approvedKey = ready.Keys.OrderBy(key => key, StringComparer.Ordinal).First();

        var result = CaseIngestionPipeline.ApplyApprovals(
            reports,
            ready,
            [approvedKey, $" {approvedKey} ", string.Empty, "   "]);

        Assert.Equal([approvedKey], result.Approved.Keys);
        Assert.Equal(3, result.AwaitingApproval);
        Assert.Equal(0, result.UnknownApprovalKeys);
    }

    [Fact]
    public async Task Publishing_without_approved_case_keys_is_refused()
    {
        var pipeline = new CaseIngestionPipeline(
            new PgVectorKnowledgeStore(
                NpgsqlDataSource.Create("Host=unused;Username=x;Password=placeholder"),
                new HashingEmbeddingModel()));

        var thrown = await Assert.ThrowsAsync<ArgumentException>(() =>
            pipeline.RunAsync(
                new EmptyCaseSource(),
                publish: true,
                "reviewer",
                Today,
                CancellationToken.None,
                approvedCaseKeys: null));

        Assert.Contains("approved case keys", thrown.Message, StringComparison.Ordinal);
    }

    private static (IReadOnlyList<CaseReport> Reports, IReadOnlyDictionary<string, KbDocumentInput> Ready) PrepareFixture()
    {
        var pipeline = new CaseIngestionPipeline(
            new PgVectorKnowledgeStore(
                NpgsqlDataSource.Create("Host=unused;Username=x;Password=placeholder"),
                new HashingEmbeddingModel()));
        var (cases, _) = CaseIngestionTests.Corpus();
        var reports = new List<CaseReport>();
        var ready = new Dictionary<string, KbDocumentInput>(StringComparer.Ordinal);

        foreach (var supportCase in cases)
        {
            var (document, report) = pipeline.Prepare(supportCase, "reviewer", Today);
            reports.Add(report);

            if (document is not null)
            {
                ready[document.SourceId] = document;
            }
        }

        Assert.Equal(4, ready.Count);
        return (reports, ready);
    }

    private sealed class EmptyCaseSource : ICaseSource
    {
        public string Name => "empty";

        public async IAsyncEnumerable<SupportCase> ReadModifiedSinceAsync(
            DateTimeOffset? watermark,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}

internal static class CaseApprovalResultAssertions
{
    public static int ReportCount(this CaseApprovalResult result, string outcome) =>
        result.Reports.Count(report => report.Outcome == outcome);
}
