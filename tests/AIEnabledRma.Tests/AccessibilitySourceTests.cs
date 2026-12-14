using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The customer's pages, read as markup: every field a visitor can type into has a label, and every
/// table has a name.
/// </summary>
/// <remarks>
/// A browser test proves that a path works in one browser with a mouse; it says nothing about what a
/// screen reader announces, which is decided by the markup. These facts are the part of that decision a
/// source file can check: an input with no label, and a table with no caption, are the two failures a
/// customer who cannot see the page cannot work around. The check is deliberately structural — it reads
/// the Razor files, not a rendered page — so it runs in the suite on every change and needs no browser.
/// </remarks>
public sealed class AccessibilitySourceTests
{
    /// <summary>
    /// Every visible field in the wizard has a label: <c>asp-for</c> on the input and
    /// <c>&lt;label asp-for="the same property"&gt;</c> in the same file. Hidden inputs carry no
    /// information a visitor reads, and a radio button is named by the text in its own card.
    /// </summary>
    [Fact]
    public void Every_visible_wizard_field_has_a_label()
    {
        var failures = new List<string>();

        foreach (var file in WizardViews())
        {
            var markup = File.ReadAllText(file);

            foreach (Match field in Regex.Matches(markup, @"<(?:input|textarea)\b[^>]*asp-for=""(?<name>[^""]+)""[^>]*>"))
            {
                var tag = field.Value;

                if (tag.Contains("type=\"hidden\"", StringComparison.OrdinalIgnoreCase)
                    || tag.Contains("type=\"radio\"", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = field.Groups["name"].Value;

                var label = $"<label asp-for=\"{name}\"></label>";

                if (!markup.Contains(label, StringComparison.Ordinal))
                {
                    failures.Add($"{Path.GetFileName(file)}: {name}");
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            "these fields have no label, so a screen reader announces an unnamed box: "
            + string.Join(", ", failures));
    }

    /// <summary>
    /// Every table has a caption or an aria-label. A table read without one is announced as "table, six
    /// rows", and the visitor has to guess whether it lists their items, the return's decisions, or a
    /// fee.
    /// </summary>
    [Fact]
    public void Every_wizard_table_has_a_caption_or_a_label()
    {
        var failures = new List<string>();

        foreach (var file in WizardViews())
        {
            var markup = File.ReadAllText(file);

            foreach (Match table in Regex.Matches(markup, @"<table\b[^>]*>"))
            {
                var end = markup.IndexOf("</table>", table.Index, StringComparison.Ordinal);

                var body = end > table.Index ? markup[table.Index..end] : string.Empty;

                var named = table.Value.Contains("aria-label=", StringComparison.OrdinalIgnoreCase)
                            || Regex.IsMatch(body, @"<caption\b");

                if (!named)
                {
                    failures.Add(Path.GetFileName(file));
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            "these tables have no caption or aria-label: " + string.Join(", ", failures));
    }

    /// <summary>
    /// The layout keeps the two things the rest of the page depends on: the skip link to
    /// <c>#main</c> and the language of the document.
    /// </summary>
    [Fact]
    public void The_layout_keeps_the_skip_link_and_the_document_language()
    {
        var layout = File.ReadAllText(
            Path.Combine(Root(), "src", "AIEnabledRma.Web", "Views", "Shared", "_Layout.cshtml"));

        Assert.Contains("<html lang=\"en\">", layout, StringComparison.Ordinal);
        Assert.Contains("<a class=\"skip\" href=\"#main\">", layout, StringComparison.Ordinal);
        Assert.Contains("<main id=\"main\"", layout, StringComparison.Ordinal);
    }

    private static IEnumerable<string> WizardViews() =>
        Directory
            .EnumerateFiles(
                Path.Combine(Root(), "src", "AIEnabledRma.Web", "Views", "RmaWizard"),
                "*.cshtml")
            .Order(StringComparer.Ordinal);

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return directory!.FullName;
    }
}
