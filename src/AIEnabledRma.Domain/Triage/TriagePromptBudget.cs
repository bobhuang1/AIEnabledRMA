namespace AIEnabledRma.Domain.Triage;

/// <summary>
/// Builds the reference block a triage prompt carries, cut to a character budget.
/// </summary>
/// <remarks>
/// Each article's snippet already has its own cap, but nothing capped their sum: six articles at the
/// snippet cap is a prompt whose size is a product of two settings, and a corpus edit cannot raise it
/// only because the sum was never named. Articles are taken in rank order and the block stops at the
/// first one that would pass the budget. An article is never cut in the middle when it would fit
/// alone: half a checklist reads as a whole one, and the model cannot tell that the last step it was
/// given was not the last step the article has.
/// <para>
/// The first article is still cut when it alone is over budget, because the alternative is sending no
/// reference material at all and letting the model answer ungrounded. The caller logs how many
/// articles were dropped, so a prompt that lost its evidence is visible in the run rather than only in
/// the answer.
/// </para>
/// </remarks>
public static class TriagePromptBudget
{
    /// <summary>
    /// The block for <paramref name="articles"/>, and how many ranked articles it left out.
    /// </summary>
    /// <param name="articles">Retrieved articles, best first.</param>
    /// <param name="maxCharacters">
    /// The most characters the block may hold. A value of zero or less is treated as
    /// <see cref="MinCharacters"/>, so a misconfiguration cannot send an empty block.
    /// </param>
    public static (string Block, int Dropped) Build(
        IReadOnlyList<RetrievedArticle> articles,
        int maxCharacters)
    {
        ArgumentNullException.ThrowIfNull(articles);

        var budget = Math.Max(MinCharacters, maxCharacters);
        var builder = new System.Text.StringBuilder();
        var dropped = 0;

        foreach (var article in articles)
        {
            var block = Format(article);

            if (builder.Length == 0)
            {
                // The best article is the evidence the answer hangs on. When it alone is over budget
                // the snippet is cut, because a cut block still grounds an answer and no block does not.
                if (block.Length > budget)
                {
                    block = string.Concat(block.AsSpan(0, budget - 1), "…");
                }
            }
            else if (builder.Length + Separator.Length + block.Length > budget)
            {
                dropped++;
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(Separator);
            }

            builder.Append(block);
        }

        return (builder.ToString(), dropped);
    }

    /// <summary>
    /// The smallest block worth sending: one article header and a little of its body. Below this the
    /// prompt would carry a title and no answer.
    /// </summary>
    public const int MinCharacters = 256;

    private const string Separator = "\n\n";

    /// <summary>
    /// One article, in the delimiters the system prompt names as data rather than instructions.
    /// </summary>
    private static string Format(RetrievedArticle article) =>
        $"<article id=\"{article.Id}\" category=\"{article.Category}\" score=\"{article.Score:0.000}\">\n"
        + $"TITLE: {article.Title}\n"
        + "<article_body>\n"
        + $"{(article.Snippet ?? string.Empty)}\n"
        + "</article_body>\n"
        + "</article>";
}
