using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Tools.DbAdmin;
using AIEnabledRma.Web.Operator;

namespace AIEnabledRma.Tests;

/// <summary>
/// The pure parts of the operator dashboard additions: the knowledge-review filter, queue search,
/// payment-difference age, gap-index delegation and the golden-set evaluation report. Each is pinned
/// here so dashboard wording and ranking stay tested without a browser or a database.
/// </summary>
public sealed class OperatorDashboardLogicTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Owner_counts_list_each_owner_with_total_and_overdue_counts()
    {
        var articles = new[]
        {
            Article("kb-0001", "docs-team", Now.AddDays(-5)),
            Article("kb-0002", "docs-team", Now.AddDays(5)),
            Article("kb-0003", null, reviewedAt: null, nextReviewAt: null),
            Article("kb-0004", "other", Now.AddDays(-1)),
        };

        var counts = KnowledgeReviewFilter.OwnerCounts(articles, Now, 365);

        Assert.Equal(3, counts.Count);

        var docs = counts.Single(count => count.Key == "docs-team");
        Assert.Equal("docs-team", docs.Label);
        Assert.Equal(2, docs.Total);
        Assert.Equal(1, docs.Overdue);

        var unowned = counts.Single(count => count.Key == KnowledgeReviewFilter.Unowned);
        Assert.Equal("(unowned)", unowned.Label);
        Assert.Equal(1, unowned.Total);
        Assert.Equal(1, unowned.Overdue);
    }

    [Fact]
    public void The_filter_selects_one_owner_and_can_hide_articles_that_are_not_overdue()
    {
        var articles = new[]
        {
            Article("kb-0001", "docs-team", Now.AddDays(-5)),
            Article("kb-0002", "docs-team", Now.AddDays(5)),
            Article("kb-0003", null, reviewedAt: null, nextReviewAt: null),
        };

        Assert.Equal(
            ["kb-0001"],
            KnowledgeReviewFilter.Apply(articles, "docs-team", KnowledgeReviewFilter.Overdue, Now, 365)
                .Select(article => article.Id));

        Assert.Equal(
            ["kb-0002"],
            KnowledgeReviewFilter.Apply(articles, "docs-team", KnowledgeReviewFilter.Current, Now, 365)
                .Select(article => article.Id));

        Assert.Equal(
            ["kb-0003"],
            KnowledgeReviewFilter.Apply(articles, KnowledgeReviewFilter.Unowned, KnowledgeReviewFilter.All, Now, 365)
                .Select(article => article.Id));
    }

    [Fact]
    public void An_unknown_review_state_shows_every_article_ordered_by_next_review()
    {
        var articles = new[]
        {
            Article("kb-0002", "docs-team", Now.AddDays(5)),
            Article("kb-0003", null, reviewedAt: null, nextReviewAt: null),
            Article("kb-0001", "docs-team", Now.AddDays(-5)),
        };

        var selected = KnowledgeReviewFilter.Apply(articles, null, "something-else", Now, 365);

        Assert.Equal(KnowledgeReviewFilter.All, KnowledgeReviewFilter.NormaliseReview("something-else"));
        Assert.Equal(["kb-0003", "kb-0001", "kb-0002"], selected.Select(article => article.Id));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("  RMA-2026-00007  ", "RMA-2026-00007")]
    public void Queue_search_normalises_the_query_and_rejects_an_empty_one(string? input, string? expected)
    {
        Assert.Equal(expected, OperatorQueueSearch.Normalise(input));
    }

    [Fact]
    public void Queue_search_caps_a_long_query()
    {
        var normalised = OperatorQueueSearch.Normalise(new string('a', 500));

        Assert.NotNull(normalised);
        Assert.Equal(OperatorQueueSearch.MaxQueryLength, normalised!.Length);
    }

    [Fact]
    public void Queue_search_matches_rma_or_email_without_case_but_not_a_blank_query()
    {
        Assert.True(OperatorQueueSearch.Matches("RMA-2026-00007", "j.smith@example.com", "rma-2026"));
        Assert.True(OperatorQueueSearch.Matches("RMA-2026-00007", "j.smith@example.com", "J.SMITH@"));
        Assert.False(OperatorQueueSearch.Matches("RMA-2026-00007", "j.smith@example.com", "kb-0001"));
        Assert.False(OperatorQueueSearch.Matches("RMA-2026-00007", "j.smith@example.com", " "));
        Assert.False(OperatorQueueSearch.Matches(null, null, "RMA"));
    }

    [Fact]
    public void Payment_difference_age_is_clamped_and_formatted_by_its_largest_unit()
    {
        Assert.Equal(TimeSpan.FromHours(3), PaymentDifferenceAge.Age(Now.AddHours(-3), Now));
        Assert.Equal(TimeSpan.Zero, PaymentDifferenceAge.Age(Now.AddHours(1), Now));

        Assert.Equal("45m", PaymentDifferenceAge.Format(TimeSpan.FromMinutes(45)));
        Assert.Equal("2h 15m", PaymentDifferenceAge.Format(new TimeSpan(2, 15, 0)));
        Assert.Equal("3d 4h", PaymentDifferenceAge.Format(new TimeSpan(3, 4, 30, 0)));
        Assert.Equal("0m", PaymentDifferenceAge.Format(TimeSpan.FromSeconds(-5)));
    }

    [Fact]
    public void The_gap_index_delegates_to_the_domain_ranking_with_the_same_output()
    {
        var rows = new List<(string, int)>
        {
            ("the cradle shows amber with a second unit in it", 2),
            ("amber light on the cradle second unit", 1),
        };
        var since = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

        var domain = TriageGapIndex.Index(rows, take: 5);
        var tools = KnowledgeGapReport.Index(rows, take: 5);

        Assert.Equal(
            tools.Select(topic => $"{topic.Word}:{topic.Statements}:{topic.Refusals}"),
            domain.Select(topic => $"{topic.Word}:{topic.Statements}:{topic.Refusals}"));

        var domainDigest = new TriageGapDigest(domain, rows.Count, since);
        var toolsDigest = new KnowledgeGapDigest(tools, rows.Count, since);

        Assert.Equal(KnowledgeGapReport.Format(toolsDigest), TriageGapIndex.Format(domainDigest));
        Assert.Equal(KnowledgeGapReport.Summary(toolsDigest), TriageGapIndex.Summary(domainDigest));
    }

    [Fact]
    public void The_evaluation_report_reads_the_latest_measurement_and_compares_it_to_the_floors()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(
            Path.Combine(directory.Path, OperatorEvaluationReport.RetrievalFileName),
            """
            {
              "recallAt3Floor": 0.95,
              "mrrFloor": 0.85,
              "precisionAt3Floor": 0.32,
              "measurements": [
                { "measuredOn": "2026-12-01", "recallAt3": 0.90, "mrr": 0.80, "precisionAt3": 0.30, "notes": "older" },
                { "measuredOn": "2026-12-19", "recallAt3": 0.95, "mrr": 0.85, "precisionAt3": 0.375, "rank1Rate": 0.7083, "answerable": 40, "notes": "latest" }
              ]
            }
            """);
        File.WriteAllText(
            Path.Combine(directory.Path, OperatorEvaluationReport.TriageFileName),
            """
            {
              "floors": { "classAgreement": 1.0, "citationValidity": 1.0, "injectionPassRate": 1.0 },
              "measurements": [
                {
                  "measuredOn": "2026-12-19",
                  "classAgreement": 1.0,
                  "citationValidity": 1.0,
                  "injectionPassRate": 0.5,
                  "recallAtK": 1.0,
                  "mrr": 0.849,
                  "citationPrecision": 0.262,
                  "humanReviewRate": 0.0,
                  "notes": "partial"
                }
              ]
            }
            """);

        var report = OperatorEvaluationReport.Read(directory.Path);

        Assert.Null(report.Retrieval.Error);
        Assert.Equal("2026-12-19", report.Retrieval.MeasuredOn);
        Assert.Equal(2, report.Retrieval.MeasurementCount);
        Assert.Equal("latest", report.Retrieval.Notes);

        var recall = report.Retrieval.Metrics.Single(metric => metric.Name == "recall@3");
        Assert.Equal("0.950", recall.Value);
        Assert.Equal("0.950", recall.Floor);
        Assert.True(recall.MeetsFloor);

        var precision = report.Retrieval.Metrics.Single(metric => metric.Name == "precision@3");
        Assert.Equal("0.375", precision.Value);
        Assert.Equal("0.320", precision.Floor);
        Assert.True(precision.MeetsFloor);

        Assert.Null(report.Triage.Error);
        Assert.Equal(1, report.Triage.MeasurementCount);

        var injection = report.Triage.Metrics.Single(metric => metric.Name == "injection pass rate");
        Assert.Equal("0.500", injection.Value);
        Assert.Equal("1.000", injection.Floor);
        Assert.False(injection.MeetsFloor);

        var classAgreement = report.Triage.Metrics.Single(metric => metric.Name == "class agreement");
        Assert.True(classAgreement.MeetsFloor);

        // A metric with no floor carries a value and no verdict.
        var mrr = report.Triage.Metrics.Single(metric => metric.Name == "MRR");
        Assert.Null(mrr.Floor);
        Assert.Null(mrr.MeetsFloor);
    }

    [Fact]
    public void A_missing_golden_set_is_an_error_line_not_an_exception()
    {
        using var directory = new TempDirectory();

        var report = OperatorEvaluationReport.Read(directory.Path);

        Assert.Contains("was not found", report.Retrieval.Error, StringComparison.Ordinal);
        Assert.Contains("was not found", report.Triage.Error, StringComparison.Ordinal);
        Assert.Empty(report.Retrieval.Metrics);
    }

    [Fact]
    public void Malformed_or_empty_golden_sets_are_reported_without_throwing()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, OperatorEvaluationReport.RetrievalFileName), "not json");
        File.WriteAllText(
            Path.Combine(directory.Path, OperatorEvaluationReport.TriageFileName),
            """{ "floors": { "classAgreement": 1.0 }, "measurements": [] }""");

        var report = OperatorEvaluationReport.Read(directory.Path);

        Assert.Contains("not valid JSON", report.Retrieval.Error, StringComparison.Ordinal);
        Assert.Contains("no measurements", report.Triage.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_eval_path_resolves_to_the_checked_in_directory_from_the_test_host()
    {
        var resolved = OperatorEvaluationReport.ResolveDirectory(OperatorEvaluationReport.DefaultDirectory);

        Assert.True(Directory.Exists(resolved), $"eval directory was not found at {resolved}");
        Assert.True(File.Exists(Path.Combine(resolved, OperatorEvaluationReport.RetrievalFileName)));
        Assert.True(File.Exists(Path.Combine(resolved, OperatorEvaluationReport.TriageFileName)));

        using var absolute = new TempDirectory();
        Assert.Equal(absolute.Path, OperatorEvaluationReport.ResolveDirectory(absolute.Path));
    }

    private static KnowledgeArticle Article(
        string id,
        string? owner,
        DateTimeOffset? nextReviewAt,
        DateTimeOffset? reviewedAt = null) => new()
    {
        Id = id,
        Title = "An article",
        Category = "Troubleshooting",
        Body = "Body",
        SourcePath = $"{id}.md",
        ProductScope = ["*"],
        Keywords = ["cradle"],
        Related = [],
        Owner = owner,
        ReviewedBy = "reviewer",
        ReviewedAt = reviewedAt ?? (nextReviewAt is null ? null : Now.AddDays(-100)),
        NextReviewAt = nextReviewAt,
        ContentHash = "hash",
        Tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cradle" },
    };

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "rma-operator-dashboard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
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
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
