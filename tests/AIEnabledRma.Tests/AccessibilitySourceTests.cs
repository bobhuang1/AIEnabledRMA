using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The pages customers and staff read, checked as markup: every visible field has a label, every
/// table has a name, and every page has a level-one heading.
/// </summary>
/// <remarks>
/// A browser test proves that a path works in one browser with a mouse; it says nothing about what a
/// screen reader announces, which is decided by the markup. These facts are the part of that decision a
/// source file can check: an input with no label, a table with no caption, and a page with no heading
/// are failures a person who cannot see the page cannot work around. The check covers the wizard, the
/// operator pages, sign-in, the error page and the shared layout, and reads the Razor files rather than
/// a rendered page, so it runs in the suite on every change and needs no browser.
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
    /// Every table on every page has a caption or an aria-label. A table read without one is
    /// announced as "table, six rows", and the reader has to guess what it lists.
    /// </summary>
    [Fact]
    public void Every_table_has_a_caption_or_a_label()
    {
        var failures = new List<string>();

        foreach (var file in AllViews())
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
    /// Every page has one level-one heading, including the operator sign-in, the access-denied page
    /// and the error page: a screen-reader user lands on the heading to learn what the page is for.
    /// </summary>
    [Fact]
    public void Every_page_view_has_a_heading()
    {
        var failures = new List<string>();

        foreach (var file in AllViews().Where(file => !Path.GetFileName(file).StartsWith('_')))
        {
            if (!Regex.IsMatch(File.ReadAllText(file), @"<h1\b"))
            {
                failures.Add(Path.GetFileName(file));
            }
        }

        Assert.True(
            failures.Count == 0,
            "these pages have no h1 heading: " + string.Join(", ", failures));
    }

    /// <summary>
    /// Every input on the operator and sign-in pages is either wrapped in a label (the pattern those
    /// pages use) or names its label with aria-label or asp-for. A bare box with a nearby text node
    /// is not a label a screen reader announces.
    /// </summary>
    [Fact]
    public void Every_field_on_operator_and_sign_in_pages_is_labelled()
    {
        var failures = new List<string>();

        foreach (var file in AllViews()
                     .Where(file => file.Contains(Path.Combine("Views", "Operator"), StringComparison.OrdinalIgnoreCase)
                         || file.Contains(Path.Combine("Views", "Home"), StringComparison.OrdinalIgnoreCase)))
        {
            var markup = File.ReadAllText(file);

            foreach (Match field in Regex.Matches(markup, @"<(?:input|textarea|select)\b[^>]*>"))
            {
                var tag = field.Value;

                if (tag.Contains("type=\"hidden\"", StringComparison.OrdinalIgnoreCase)
                    || tag.Contains("type=\"submit\"", StringComparison.OrdinalIgnoreCase)
                    || tag.Contains("type=\"button\"", StringComparison.OrdinalIgnoreCase)
                    || tag.Contains("aria-label=", StringComparison.OrdinalIgnoreCase)
                    || tag.Contains("asp-for=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var open = markup.LastIndexOf("<label", field.Index, StringComparison.OrdinalIgnoreCase);
                var close = markup.LastIndexOf("</label>", field.Index, StringComparison.OrdinalIgnoreCase);

                if (open < 0 || close > open)
                {
                    failures.Add(Path.GetFileName(file));
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            "these fields sit outside a label: " + string.Join(", ", failures));
    }

    private static IEnumerable<string> WizardViews() =>
        Directory
            .EnumerateFiles(
                Path.Combine(Root(), "src", "AIEnabledRma.Web", "Views", "RmaWizard"),
                "*.cshtml")
            .Order(StringComparer.Ordinal);

    private static IEnumerable<string> AllViews() =>
        Directory
            .EnumerateFiles(
                Path.Combine(Root(), "src", "AIEnabledRma.Web", "Views"),
                "*.cshtml",
                SearchOption.AllDirectories)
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
