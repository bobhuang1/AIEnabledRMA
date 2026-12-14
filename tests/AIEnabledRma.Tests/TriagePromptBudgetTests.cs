using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Triage;

namespace AIEnabledRma.Tests;

/// <summary>
/// The prompt's reference block is bounded as a whole, not only per article.
/// </summary>
/// <remarks>
/// Six snippets at the snippet cap is a prompt whose size is the product of two settings, and a hosted
/// provider bills per token and refuses a request past its limit. A bundle that grew to twelve
/// articles therefore grew the bill and, past the limit, turned every triage into the fail-closed
/// fallback. These facts pin the cut, the order it keeps, and the rule that an article is never split
/// unless it is the only one.
/// </remarks>
public sealed class TriagePromptBudgetTests
{
    [Fact]
    public void Every_article_is_kept_when_the_block_fits()
    {
        var (block, dropped) = TriagePromptBudget.Build([Article("kb-0001"), Article("kb-0002")], 10_000);

        Assert.Equal(0, dropped);
        Assert.Contains("kb-0001", block, StringComparison.Ordinal);
        Assert.Contains("kb-0002", block, StringComparison.Ordinal);
    }

    /// <summary>
    /// The block stops at the budget in rank order: the best article is the evidence the answer hangs
    /// on, so a budget that allows one article keeps that one.
    /// </summary>
    [Fact]
    public void The_budget_is_spent_in_rank_order_and_the_lost_articles_are_counted()
    {
        // One block is just over 120 characters, so two cannot share a 200-character budget.
        var articles = new[] { Article("kb-0001"), Article("kb-0002"), Article("kb-0003") };

        var (block, dropped) = TriagePromptBudget.Build(articles, 200);

        Assert.True(block.Length <= 200, $"the block was {block.Length} characters");
        Assert.Contains("kb-0001", block, StringComparison.Ordinal);
        Assert.DoesNotContain("kb-0002", block, StringComparison.Ordinal);
        Assert.Equal(2, dropped);
    }

    /// <summary>
    /// An article is not cut in half to make it fit beside another: half a checklist reads as a whole
    /// one, and the model cannot tell that the step it was given was not the last step the article has.
    /// </summary>
    [Fact]
    public void An_article_that_does_not_fit_whole_is_left_out_rather_than_cut()
    {
        var longBody = new string('x', 400);

        var (block, dropped) = TriagePromptBudget.Build(
            [Article("kb-0001", body: "short body"), Article("kb-0002", body: longBody)],
            300);

        Assert.Equal(1, dropped);
        Assert.Contains("kb-0001", block, StringComparison.Ordinal);
        Assert.DoesNotContain("kb-0002", block, StringComparison.Ordinal);
        Assert.DoesNotContain("xx", block, StringComparison.Ordinal);
    }

    /// <summary>
    /// The best article alone over the budget is still sent, cut: a cut block grounds an answer and no
    /// block does not. It is the one case where an article is split, and the cut stays inside the budget.
    /// </summary>
    [Fact]
    public void The_only_article_is_cut_rather_than_dropped_entirely()
    {
        var (block, dropped) = TriagePromptBudget.Build([Article("kb-0001", body: new string('x', 4000))], 300);

        Assert.Equal(0, dropped);
        Assert.Equal(300, block.Length);
        Assert.Contains("kb-0001", block, StringComparison.Ordinal);
    }

    /// <summary>
    /// A misconfigured budget cannot empty the prompt: the prompt carries a title and a little of the
    /// body, or the model is asked to answer with nothing in front of it.
    /// </summary>
    [Fact]
    public void A_budget_below_the_minimum_is_raised_to_it()
    {
        var (block, _) = TriagePromptBudget.Build([Article("kb-0001")], 1);

        Assert.True(block.Length > 1);
        Assert.Contains("<article_body>", block, StringComparison.Ordinal);
    }

    private static RetrievedArticle Article(string id, string body = "hold the power button for ten seconds") => new()
    {
        Id = id,
        Title = "power fault",
        Category = "power",
        Score = 0.9d,
        Snippet = body,
    };
}
