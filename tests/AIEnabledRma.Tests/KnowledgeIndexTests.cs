using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Rag;
using Microsoft.Extensions.Options;

namespace AIEnabledRma.Tests;

/// <summary>
/// Retrieval is the only place product scoping is enforced, so these tests treat the
/// scope gate as a security boundary rather than a ranking preference: a session must
/// never be handed guidance written for a product it is not holding, however it got
/// there — direct match or a <c>related</c> link.
/// </summary>
public sealed class KnowledgeIndexTests
{
    private static KnowledgeIndex Build(
        IReadOnlyList<Rag.Knowledge.KnowledgeArticle> articles,
        string[]? enabledFamilies = null,
        RagRetrievalOptions? retrieval = null) =>
        new(
            TestData.LoadResult(articles),
            Options.Create(retrieval ?? new RagRetrievalOptions()),
            Options.Create(new RagOptions { EnabledProductFamilies = enabledFamilies ?? [] }));

    private static KnowledgeRetrievalQuery Query(
        string text, string[]? scope = null, int topK = 3, string[]? categoryHints = null) => new()
    {
        Query = text,
        ScopeTokens = scope?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [],
        TopK = topK,
        CategoryHints = categoryHints ?? [],
    };

    // ---------- abstention by coverage ----------

    /// <summary>
    /// The coverage floor reads the customer's words, not the product context the pipeline adds.
    /// </summary>
    /// <remarks>
    /// A triage query carries the model and product names, and no article repeats them. Counting them
    /// in the denominator refused a short question the corpus answers, which is how a sanitisation
    /// test in <c>KnowledgeBaseHardeningTests</c> started arriving with an empty prompt.
    /// </remarks>
    [Fact]
    public void Product_context_in_the_query_does_not_dilute_the_coverage_floor()
    {
        var index = Build(
            [TestData.Article("kb-0001", body: "hold the power button for ten seconds")],
            retrieval: new RagRetrievalOptions { MinimumCoverage = 0.5 });

        Assert.Single(index.Search(Query("the power button does nothing")).Articles);

        // The same question with the device names appended: without Question, the floor sees nine
        // words instead of six, the share falls under the floor, and the answer disappears.
        Assert.Single(index.Search(new KnowledgeRetrievalQuery
        {
            Query = "the power button does nothing VW-100 Vertex Widget",
            Question = "the power button does nothing",
            ScopeTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        }).Articles);
    }

    /// <summary>
    /// A question the corpus cannot answer comes back with nothing: the best article has to contain a
    /// share of the question's own words, and a question about a refund shares one word, "unit", with
    /// an article about a unit that will not power on.
    /// </summary>
    /// <remarks>
    /// This is the red case for the floor. With the coverage test removed from
    /// <see cref="KnowledgeIndex.Search"/> the first assertion fails with three citations for a
    /// question the corpus cannot answer, because one shared word is enough for BM25 to rank it.
    /// </remarks>
    [Fact]
    public void A_question_the_corpus_cannot_answer_returns_nothing_at_the_coverage_floor()
    {
        var index = Build(
            [TestData.Article("kb-0001", body: "the unit will not power on and the indicator is dark")],
            retrieval: new RagRetrievalOptions { MinimumCoverage = 0.5 });

        // One shared word out of four is not an answer, and without the floor it is a citation.
        Assert.Empty(index.Search(Query("can I get a refund because the unit arrived late")).Articles);

        // The same article, asked about what it says, is still an answer.
        Assert.NotEmpty(index.Search(Query("the unit will not power on")).Articles);
    }

    /// <summary>
    /// The same floor on two corpora of different sizes. A share of the question does not move when the
    /// corpus grows, which is what the raw score floor it replaces could not say: a BM25 value tuned on
    /// the retrieval set refused a legitimate triage question on the same corpus.
    /// </summary>
    [Fact]
    public void The_coverage_floor_means_the_same_thing_on_a_corpus_of_any_size()
    {
        static Rag.Knowledge.KnowledgeArticle Charge() =>
            TestData.Article("kb-0001", body: "the charge light blinks amber when the cradle contacts are dirty");

        var small = Build([Charge()], retrieval: new RagRetrievalOptions { MinimumCoverage = 0.5 });

        var large = Build(
            [
                Charge(),
                TestData.Article("kb-0002", body: "the screen stays black after a firmware update"),
                TestData.Article("kb-0003", body: "the scan trigger does not fire when it is pressed"),
                TestData.Article("kb-0004", body: "the unit will not pair with the phone over bluetooth"),
                TestData.Article("kb-0005", body: "the host software does not detect the unit when it is plugged in"),
                TestData.Article("kb-0006", body: "a deep scratch across the scan window is not a fault"),
            ],
            retrieval: new RagRetrievalOptions { MinimumCoverage = 0.5 });

        // The answerable question is answered by both, and the unanswerable one is refused by both:
        // the decision is about the question, not about how many articles sit beside it.
        Assert.NotEmpty(small.Search(Query("charge light blinks amber dirty contacts")).Articles);
        Assert.NotEmpty(large.Search(Query("charge light blinks amber dirty contacts")).Articles);

        Assert.Empty(small.Search(Query("can I get a refund because the unit arrived late")).Articles);
        Assert.Empty(large.Search(Query("can I get a refund because the unit arrived late")).Articles);
    }

    /// <summary>
    /// An article that covers exactly the floor is kept. The rule is "at least this share", so a value
    /// that landed on the boundary by rounding still answers.
    /// </summary>
    [Fact]
    public void An_article_that_covers_exactly_the_floor_is_kept()
    {
        var index = Build(
            [TestData.Article("kb-0001", body: "battery replacement is not covered")],
            retrieval: new RagRetrievalOptions { MinimumCoverage = 0.5 });

        // "battery dead" is two words, and the article holds one of them.
        Assert.Single(index.Search(Query("battery dead")).Articles);
    }

    /// <summary>
    /// The default is the measured value, not a number chosen because it looked reasonable: the sweep
    /// on the retrieval set is the reason 0.25 is here, and the triage set is the reason it is not 0.30.
    /// </summary>
    [Fact]
    public void The_default_coverage_floor_is_the_measured_value() =>
        Assert.Equal(0.25, new RagRetrievalOptions().MinimumCoverage);

    /// <summary>
    /// An abstention says so, and says how close it was. An empty list alone cannot be told apart
    /// from a corpus with nothing in scope, and the caller owes the customer a different sentence for
    /// each: "no article covers this" is a gap to fill, "we have no articles for your product" is a
    /// refusal the scope guard already makes.
    /// </summary>
    [Fact]
    public void A_question_below_the_floor_is_reported_as_an_abstention_with_its_coverage()
    {
        var index = Build(
            [TestData.Article("kb-0001", body: "the unit will not power on and the indicator is dark")],
            retrieval: new RagRetrievalOptions { MinimumCoverage = 0.5 });

        var result = index.Search(Query("can I get a refund because the unit arrived late"));

        Assert.Empty(result.Articles);
        Assert.True(result.Abstained);
        Assert.False(result.CorpusOutOfScope);

        // Some words of the question did reach the article, so the share is above zero and below the
        // floor: the pipeline asks a question back rather than claiming the corpus has never heard of
        // the topic. The exact share is the tokeniser's business, the band is the decision's.
        Assert.True(result.BestCoverage > 0d);
        Assert.True(result.BestCoverage < 0.5d);
    }

    // ---------- score and query shape ----------

    [Fact]
    public void An_empty_corpus_is_built_and_reports_out_of_scope()
    {
        var index = Build([]);

        var result = index.Search(Query("power fault"));

        Assert.True(result.CorpusOutOfScope);
        Assert.Empty(result.Articles);
    }

    [Fact]
    public void A_null_query_is_refused_before_the_corpus_is_read()
    {
        var index = Build([TestData.Article("kb-0001", body: "power fault")]);

        Assert.Throws<ArgumentNullException>(() => index.Search(null!));
    }

    [Fact]
    public void Scores_use_the_corpus_average_length_and_the_question_coverage()
    {
        var index = Build(
            [
                TestData.Article("kb-0001", title: "x", body: "power"),
                TestData.Article("kb-0002", title: "x", body: "power noise other more extra"),
            ]);

        var result = index.Search(Query("power fault"));

        Assert.Equal("kb-0001", result.Articles[0].Id);

        // A two-article corpus with lengths 1 and 5 (average 3), b 0.5, and one matched word of
        // two: the score depends on the average length, the BM25 term, and the coverage share.
        var idf = Math.Log(1d + (0.5d / 2.5d));
        var normalization = 1.5d * (1d - 0.5d + 0.5d * (1d / 3d));
        var expected = Math.Round(0.5d * idf * (2.5d / (1d + normalization)), 3);

        Assert.Equal(expected, result.Articles[0].Score, 3);
    }

    [Fact]
    public void A_matching_category_hint_adds_its_boost_to_the_score()
    {
        var index = Build(
            [TestData.Article("kb-0001", title: "power fault", body: "power fault", category: "power")]);

        var result = index.Search(Query("power fault", categoryHints: ["power"]));

        var idf = Math.Log(1d + (0.5d / 1.5d));
        Assert.Equal(Math.Round((2d * idf) + 0.25d, 3), result.Articles[0].Score, 3);
    }

    [Fact]
    public void A_non_matching_category_hint_adds_no_boost()
    {
        var index = Build(
            [TestData.Article("kb-0001", title: "power fault", body: "power fault", category: "power")]);

        var result = index.Search(Query("power fault", categoryHints: ["charging"]));

        var idf = Math.Log(1d + (0.5d / 1.5d));
        Assert.Equal(Math.Round(2d * idf, 3), result.Articles[0].Score, 3);
    }

    [Fact]
    public void The_configured_term_and_coverage_weights_scale_the_score()
    {
        var index = Build(
            [TestData.Article("kb-0001", title: "power fault", body: "power fault")],
            retrieval: new RagRetrievalOptions { TermFrequencyWeight = 2d, CoverageWeight = 3d });

        var result = index.Search(Query("power fault"));

        var idf = Math.Log(1d + (0.5d / 1.5d));
        Assert.Equal(Math.Round(2d * idf * 2d * 3d, 3), result.Articles[0].Score, 3);
    }

    [Fact]
    public void A_related_expansion_score_decays_by_rank()
    {
        var index = Build(
            [
                TestData.Article("kb-0001", title: "power fault", body: "power fault", related: ["kb-0002"]),
                TestData.Article("kb-0002", title: "zzzz", body: "qqqq"),
            ]);

        var result = index.Search(Query("power fault"));

        Assert.Equal(["kb-0001", "kb-0002"], result.Articles.Select(a => a.Id));

        var top = 2d * Math.Log(2d);
        Assert.Equal(Math.Round(top, 4), result.Articles[0].Score, 4);
        Assert.Equal(Math.Round(top / 2d, 4), result.Articles[1].Score, 4);
    }

    [Fact]
    public void A_question_of_only_function_words_reports_zero_coverage()
    {
        var index = Build([TestData.Article("kb-0001", title: "power fault", body: "power fault")]);

        var result = index.Search(Query("the and of"));

        Assert.True(result.Abstained);
        Assert.Equal(0d, result.BestCoverage);
    }

    [Fact]
    public void Articles_with_the_same_score_are_ordered_by_id()
    {
        var index = Build(
            [
                TestData.Article("kb-0002", title: "power fault", body: "power fault"),
                TestData.Article("kb-0001", title: "power fault", body: "power fault"),
            ]);

        var result = index.Search(Query("power fault"));

        Assert.Equal(["kb-0001", "kb-0002"], result.Articles.Select(a => a.Id));
    }

    [Fact]
    public void An_article_at_the_score_floor_is_kept()
    {
        var idf = Math.Log(1d + (0.5d / 1.5d));

        var index = Build(
            [TestData.Article("kb-0001", title: "power", body: "power")],
            retrieval: new RagRetrievalOptions { ScoreFloor = idf });

        var result = index.Search(Query("power"));

        Assert.Single(result.Articles);
    }

    [Fact]
    public void A_category_hint_cannot_turn_a_query_with_no_matching_word_into_a_candidate()
    {
        var index = Build(
            [TestData.Article("kb-0001", title: "power fault", body: "power fault", category: "power")],
            retrieval: new RagRetrievalOptions { MinimumCoverage = 0d });

        var result = index.Search(Query("zzzz", categoryHints: ["power"]));

        Assert.Empty(result.Articles);
        Assert.True(result.Abstained);
    }

    [Fact]
    public void A_scoped_article_with_two_families_matches_when_one_is_in_scope()
    {
        var index = Build(
            [
                TestData.Article(
                    "kb-0018",
                    body: "second slot not charging amber",
                    scope: ["Vertex Widget", "Nimbus Beacon"]),
            ],
            enabledFamilies: ["Vertex Widget", "Nimbus Beacon"]);

        var result = index.Search(Query("second slot not charging", ["Vertex Widget"]));

        Assert.Single(result.Articles);
    }

    [Fact]
    public void Scope_matching_uses_any_session_token_not_all_of_them()
    {
        // Neither session token is the family exactly, so the fuzzy match runs: the longer token
        // reaches the family and the other token does not. Any accepts the article; All would drop it.
        var index = Build(
            [TestData.Article("kb-0018", body: "second slot not charging amber", scope: ["Vertex Widget"])],
            enabledFamilies: ["Vertex Widget"]);

        var result = index.Search(Query("second slot not charging", ["Nimbus Beacon", "Vertex Widget Pro"]));

        Assert.Single(result.Articles);
    }

    // ---------- snippet ----------

    [Fact]
    public void Snippet_keeps_matching_paragraphs_and_headings_in_hit_order()
    {
        var body = string.Join(
            "\n\n",
            [
                "unrelated filler paragraph",
                " # Steps",
                "power fault beta gamma delta",
                "power fault alpha",
                "power only",
            ]);
        var index = Build([TestData.Article("kb-0001", title: "power fault", body: body)]);

        var snippet = Assert.Single(index.Search(Query("power fault")).Articles).Snippet;
        Assert.NotNull(snippet);

        Assert.DoesNotContain("unrelated", snippet);
        Assert.True(
            snippet.IndexOf("power fault alpha", StringComparison.Ordinal)
                < snippet.IndexOf("power fault beta gamma delta", StringComparison.Ordinal),
            "the shorter paragraph with the same hits comes first");
        Assert.True(
            snippet.IndexOf("power fault beta gamma delta", StringComparison.Ordinal)
                < snippet.IndexOf("power only", StringComparison.Ordinal),
            "two hits rank above one");
        Assert.True(
            snippet.IndexOf("power only", StringComparison.Ordinal)
                < snippet.IndexOf("# Steps", StringComparison.Ordinal),
            "the heading is kept after the matching paragraphs");
        Assert.Contains("# Steps", snippet.Split('\n').Select(line => line.TrimEnd('\r')));
    }

    [Fact]
    public void A_snippet_stops_at_the_character_ceiling_without_a_truncation_marker()
    {
        var maximum = RagRetrievalOptions.MaxSnippetCharacters;
        var first = "power fault " + new string('a', maximum - Environment.NewLine.Length - "power fault ".Length);
        var body = first + "\n\n" + "power second";
        var index = Build([TestData.Article("kb-0001", title: "power fault", body: body)]);

        var snippet = Assert.Single(index.Search(Query("power fault")).Articles).Snippet;
        Assert.NotNull(snippet);

        Assert.False(
            snippet.EndsWith("…", StringComparison.Ordinal),
            "a snippet that fits under the ceiling must not end with the truncation marker");
    }

    [Fact]
    public void A_snippet_at_the_character_ceiling_is_truncated_with_its_marker()
    {
        var maximum = RagRetrievalOptions.MaxSnippetCharacters;
        var body = "power fault " + new string('a', maximum - "power fault ".Length);
        var index = Build([TestData.Article("kb-0001", title: "power fault", body: body)]);

        var snippet = Assert.Single(index.Search(Query("power fault")).Articles).Snippet;
        Assert.NotNull(snippet);

        Assert.Equal(maximum, snippet.Length);
        Assert.EndsWith("…", snippet, StringComparison.Ordinal);
    }

    // ---------- scope gate ----------

    [Fact]
    public void Universal_articles_are_candidates_without_any_scope()
    {
        var index = Build([TestData.Article("kb-0001", body: "will not power on indicator dark")]);

        var result = index.Search(Query("will not power on"));

        Assert.Single(result.Articles);
    }

    [Fact]
    public void Scoped_article_is_inert_when_no_family_is_enabled()
    {
        // Enabling nothing must not be the same as enabling everything. A deployment that
        // has not opted in should get universal guidance only.
        var index = Build(
            [TestData.Article("kb-0018", body: "second slot not charging amber", scope: ["Vertex Widget"])],
            enabledFamilies: []);

        var result = index.Search(Query("second slot not charging", ["Vertex Widget"]));

        Assert.Empty(result.Articles);
    }

    [Fact]
    public void Scoped_article_is_returned_when_family_is_enabled_and_session_matches()
    {
        var index = Build(
            [TestData.Article("kb-0018", body: "second slot not charging amber", scope: ["Vertex Widget"])],
            enabledFamilies: ["Vertex Widget"]);

        var result = index.Search(Query("second slot not charging", ["Vertex Widget"]));

        Assert.Single(result.Articles);
        Assert.Equal("kb-0018", result.Articles[0].Id);
    }

    [Fact]
    public void Scoped_article_is_excluded_for_a_different_family()
    {
        var index = Build(
            [TestData.Article("kb-0018", body: "second slot not charging amber", scope: ["Vertex Widget"])],
            enabledFamilies: ["Vertex Widget", "Nimbus Beacon"]);

        var result = index.Search(Query("second slot not charging", ["Nimbus Beacon"]));

        Assert.Empty(result.Articles);
    }

    [Fact]
    public void Unscoped_session_gets_no_product_specific_articles()
    {
        var index = Build(
            [
                TestData.Article("kb-0001", body: "will not power on indicator dark"),
                TestData.Article("kb-0018", body: "second slot not charging amber", scope: ["Vertex Widget"]),
            ],
            enabledFamilies: ["Vertex Widget"]);

        var result = index.Search(Query("will not power on", scope: null));

        // The fail-closed direction: an unidentified product gets generic advice only.
        Assert.Equal(["kb-0001"], result.Articles.Select(a => a.Id));
    }

    [Fact]
    public void Reports_corpus_out_of_scope_when_nothing_survives_the_gate()
    {
        var index = Build(
            [TestData.Article("kb-0018", body: "second slot not charging", scope: ["Vertex Widget"])],
            enabledFamilies: ["Vertex Widget"]);

        var result = index.Search(Query("second slot", ["Nimbus Beacon"]));

        Assert.True(result.CorpusOutOfScope);

        // Not an abstention: the two empty lists mean different things, and the pipeline answers them
        // with a refusal and a handoff respectively.
        Assert.False(result.Abstained);
    }

    // ---------- related-article expansion ----------

    [Fact]
    public void Related_expansion_pulls_in_a_sibling()
    {
        var index = Build(
            [
                TestData.Article("kb-0001", title: "will not power on", related: ["kb-0002"]),
                TestData.Article("kb-0002", title: "cradle not charging", body: "cradle supply fault"),
            ]);

        var result = index.Search(Query("will not power on", topK: 3));

        var ids = result.Articles.Select(a => a.Id).ToList();

        // Expansion is the whole point of a short question: one term should still reach the
        // step-by-step page its neighbour names.
        Assert.Equal("kb-0001", ids[0]);
        Assert.Contains("kb-0002", ids);
    }

    [Fact]
    public void Related_expansion_does_not_cross_product_families()
    {
        var index = Build(
            [
                TestData.Article(
                    "kb-0018",
                    title: "multi-slot cradle second unit",
                    body: "multi-slot second unit queue docks oxidation",
                    scope: ["Vertex Widget"],
                    related: ["kb-0002", "kb-0019"]),
                TestData.Article("kb-0002", title: "cradle not charging", body: "cradle supply fault"),
                TestData.Article(
                    "kb-0019",
                    title: "beacon stalled dock",
                    body: "stalled dock pogo pins amber",
                    scope: ["Nimbus Beacon"]),
            ],
            enabledFamilies: ["Vertex Widget", "Nimbus Beacon"]);

        var result = index.Search(
            Query("multi-slot second unit queue docks oxidation", ["Vertex Widget"], topK: 3));

        var ids = result.Articles.Select(a => a.Id).ToList();

        Assert.Equal("kb-0018", ids[0]);
        Assert.Contains("kb-0002", ids);
        Assert.DoesNotContain("kb-0019", ids);
    }

    [Fact]
    public void Related_expansion_ignores_ids_that_do_not_exist()
    {
        var index = Build(
            [
                TestData.Article("kb-0001", title: "will not power on", related: ["kb-9999"]),
                TestData.Article("kb-0002", title: "cradle not charging", body: "cradle supply fault"),
            ]);

        var result = index.Search(Query("will not power on", topK: 3));

        Assert.DoesNotContain(result.Articles, a => a.Id == "kb-9999");
    }

    [Fact]
    public void Expansion_respects_the_top_k_ceiling()
    {
        var index = Build(
            [
                TestData.Article("kb-0001", title: "alpha fault", related: ["kb-0002", "kb-0003", "kb-0004"]),
                TestData.Article("kb-0002", title: "beta fault", body: "beta detail"),
                TestData.Article("kb-0003", title: "gamma fault", body: "gamma detail"),
                TestData.Article("kb-0004", title: "delta fault", body: "delta detail"),
            ]);

        var result = index.Search(Query("alpha fault", topK: 2));

        Assert.Equal(2, result.Articles.Count);
    }

    [Fact]
    public void Expansion_can_be_switched_off_by_configuration()
    {
        // The sibling shares no vocabulary with the query, so it can only reach the result
        // through the related link. That makes the setting observable at all: with a
        // lexically similar sibling the two runs would look identical either way.
        var index = Build(
            [
                TestData.Article("kb-0001", title: "alpha fault", body: "alpha fault", related: ["kb-0002"]),
                TestData.Article("kb-0002", title: "zzzz", body: "qqqq wwww eeee"),
            ],
            retrieval: new RagRetrievalOptions { MaxRelatedExpansions = 0 });

        var result = index.Search(Query("alpha fault", topK: 3));

        Assert.DoesNotContain(result.Articles, a => a.Id == "kb-0002");
    }

    [Fact]
    public void Expansion_pulls_in_a_sibling_with_no_lexical_overlap()
    {
        var index = Build(
            [
                TestData.Article("kb-0001", title: "alpha fault", body: "alpha fault", related: ["kb-0002"]),
                TestData.Article("kb-0002", title: "zzzz", body: "qqqq wwww eeee"),
            ]);

        var result = index.Search(Query("alpha fault", topK: 3));

        Assert.Contains(result.Articles, a => a.Id == "kb-0002");
    }

    // ---------- general retrieval behaviour ----------

    [Fact]
    public void Returns_nothing_for_a_query_matching_nothing()
    {
        var index = Build([TestData.Article("kb-0001", title: "power fault", body: "indicator dark")]);

        var result = index.Search(Query("zzzz completely unrelated qqqq"));

        Assert.Empty(result.Articles);
    }

    [Fact]
    public void Snippet_is_present_and_bounded()
    {
        var longBody = string.Join(" ", Enumerable.Repeat("fault detail sentence", 500));
        var index = Build([TestData.Article("kb-0001", title: "power fault", body: longBody)]);

        var result = index.Search(Query("power fault", topK: 1));

        var article = Assert.Single(result.Articles);
        Assert.NotNull(article.Snippet);
        Assert.True(
            article.Snippet.Length <= RagRetrievalOptions.MaxSnippetCharacters,
            $"snippet was {article.Snippet.Length} chars");
    }

    [Fact]
    public void Scope_matching_tolerates_a_longer_session_token()
    {
        // Sessions carry whatever the catalogue gave them ("Vertex Widget Pro"), while the
        // article names the family it was written for.
        var index = Build(
            [TestData.Article("kb-0018", body: "second slot not charging", scope: ["Vertex Widget"])],
            enabledFamilies: ["Vertex Widget"]);

        var result = index.Search(Query("second slot not charging", ["Vertex Widget Pro"]));

        Assert.Single(result.Articles);
    }
}
