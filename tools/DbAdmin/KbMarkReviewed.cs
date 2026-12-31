using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AIEnabledRma.Rag.Knowledge;

namespace AIEnabledRma.Tools.DbAdmin;

/// <summary>
/// One planned "mark reviewed" change: the article bytes and manifest content that `--apply`
/// writes, plus what changed. Plan first so a dry run can show the result before any file moves.
/// </summary>
public sealed record MarkReviewedChange(
    string Root,
    string ArticleId,
    string RelativePath,
    string ArticlePath,
    string ManifestPath,
    string ReviewedBy,
    DateOnly ReviewedAt,
    DateOnly NextReview,
    string OldHash,
    string NewHash,
    string NewArticleContent,
    string NewManifestContent,
    bool ManifestExists,
    bool ManifestEntryAdded,
    IReadOnlyList<string> FieldChanges);

public sealed record MarkReviewedPlanResult(MarkReviewedChange? Change, string? Error)
{
    public bool Succeeded => Change is not null;

    public static MarkReviewedPlanResult Fail(string error) => new(null, error);

    public static MarkReviewedPlanResult Ok(MarkReviewedChange change) => new(change, null);
}

/// <summary>
/// Marks one knowledge article as reviewed and keeps the reviewed-hash manifest in step in the same
/// operation, so the front matter date and the hash a reviewer signed off cannot drift apart.
/// </summary>
/// <remarks>
/// Updates only the front-matter fields <c>reviewed_by</c>, <c>reviewed_at</c> and
/// <c>next_review</c>, and only the article's own line in <see cref="KnowledgeBaseLoader.ReviewedHashesFileName"/>.
/// Other articles, other manifest lines, the body and the file's existing line endings are kept.
/// Dry run is the default in the command; <see cref="Apply"/> writes the planned bytes.
/// </remarks>
public static class KbMarkReviewed
{
    public const string DateFormat = "yyyy-MM-dd";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly Regex FrontMatterRegex = new(
        @"\A---(?<nl>\r?\n)(?<front>[\s\S]*?)(?<nl2>\r?\n)---(?<tail>\r?\n|\z)",
        RegexOptions.CultureInvariant);

    public static MarkReviewedPlanResult Plan(
        string root,
        string articleId,
        string reviewedBy,
        DateOnly reviewedAt,
        DateOnly nextReview)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return MarkReviewedPlanResult.Fail("A knowledge-base path is required.");
        }

        if (string.IsNullOrWhiteSpace(articleId))
        {
            return MarkReviewedPlanResult.Fail("An article id is required (--id).");
        }

        if (string.IsNullOrWhiteSpace(reviewedBy))
        {
            return MarkReviewedPlanResult.Fail("A reviewer name is required (--by).");
        }

        if (nextReview < reviewedAt)
        {
            return MarkReviewedPlanResult.Fail(
                $"The next review date {nextReview.ToString(DateFormat, CultureInfo.InvariantCulture)} "
                + $"is before the reviewed date {reviewedAt.ToString(DateFormat, CultureInfo.InvariantCulture)}.");
        }

        articleId = articleId.Trim();
        reviewedBy = reviewedBy.Trim();

        if (!Directory.Exists(root))
        {
            return MarkReviewedPlanResult.Fail($"Knowledge-base directory not found: {root}");
        }

        var rootFull = Path.GetFullPath(root);
        var matches = new List<(string File, byte[] Bytes, string Raw, Match Match, string Id)>();

        var files = Directory
            .EnumerateFiles(root, "*.md", SearchOption.AllDirectories)
            .Where(file => !string.Equals(Path.GetFileName(file), "README.md", StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => file, StringComparer.Ordinal)
            .ToList();

        foreach (var file in files)
        {
            byte[] bytes;
            string raw;

            try
            {
                bytes = File.ReadAllBytes(file);
                raw = StrictUtf8.GetString(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return MarkReviewedPlanResult.Fail($"Could not read {file}: {ex.Message}");
            }
            catch (DecoderFallbackException)
            {
                return MarkReviewedPlanResult.Fail($"{file} is not valid UTF-8.");
            }

            var match = FrontMatterRegex.Match(raw);
            if (!match.Success)
            {
                continue;
            }

            var id = ReadId(match.Groups["front"].Value);
            if (!string.Equals(id, articleId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matches.Add((file, bytes, raw, match, id!));
        }

        if (matches.Count == 0)
        {
            return MarkReviewedPlanResult.Fail($"No article with id '{articleId}' was found under {root}.");
        }

        if (matches.Count > 1)
        {
            return MarkReviewedPlanResult.Fail(
                $"More than one article has id '{articleId}': "
                + $"{string.Join(", ", matches.Select(match => Path.GetRelativePath(rootFull, match.File).Replace('\\', '/')))}.");
        }

        var selected = matches[0];
        var newline = selected.Match.Groups["nl"].Value == "\r\n" ? "\r\n" : "\n";
        var frontLines = selected.Match.Groups["front"].Value
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .ToList();

        var changes = new List<string>();
        var reviewedAtText = reviewedAt.ToString(DateFormat, CultureInfo.InvariantCulture);
        var nextReviewText = nextReview.ToString(DateFormat, CultureInfo.InvariantCulture);

        ReplaceOrAdd(frontLines, "reviewed_by", reviewedBy, changes);
        ReplaceOrAdd(frontLines, "reviewed_at", reviewedAtText, changes);
        ReplaceOrAdd(frontLines, "next_review", nextReviewText, changes);

        var tail = selected.Match.Groups["tail"].Value;
        var rest = selected.Raw[selected.Match.Length..];
        var newRaw = "---" + newline + string.Join(newline, frontLines) + newline + "---" + tail + rest;
        var newBytes = Utf8NoBom.GetBytes(newRaw);
        var oldHash = Hash(selected.Bytes);
        var newHash = Hash(newBytes);
        var relativePath = Path.GetRelativePath(rootFull, selected.File).Replace('\\', '/');
        var manifestPath = Path.Combine(rootFull, KnowledgeBaseLoader.ReviewedHashesFileName);

        var manifestExists = File.Exists(manifestPath);
        var manifestEntryAdded = false;
        string newManifestContent;

        if (manifestExists)
        {
            string manifestRaw;
            try
            {
                var manifestBytes = File.ReadAllBytes(manifestPath);
                manifestRaw = StrictUtf8.GetString(manifestBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return MarkReviewedPlanResult.Fail($"Could not read {manifestPath}: {ex.Message}");
            }
            catch (DecoderFallbackException)
            {
                return MarkReviewedPlanResult.Fail($"{manifestPath} is not valid UTF-8.");
            }

            var manifestNewline = manifestRaw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var hadTrailingNewline = manifestRaw.EndsWith('\n');
            var manifestLines = manifestRaw
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n')
                .ToList();

            if (hadTrailingNewline)
            {
                manifestLines.RemoveAt(manifestLines.Count - 1);
            }

            var found = false;

            for (var i = 0; i < manifestLines.Count; i++)
            {
                var trimmed = manifestLines[i].Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                var parts = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2)
                {
                    continue;
                }

                if (!NormalisePath(parts[1]).Equals(relativePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                manifestLines[i] = $"{newHash}  {relativePath}";
                found = true;
                break;
            }

            if (!found)
            {
                manifestLines.Add($"{newHash}  {relativePath}");
                manifestEntryAdded = true;
            }

            newManifestContent = string.Join(manifestNewline, manifestLines)
                + (hadTrailingNewline || manifestEntryAdded ? manifestNewline : string.Empty);
        }
        else
        {
            newManifestContent = $"{newHash}  {relativePath}\n";
            manifestEntryAdded = true;
        }

        var change = new MarkReviewedChange(
            rootFull,
            selected.Id,
            relativePath,
            selected.File,
            manifestPath,
            reviewedBy,
            reviewedAt,
            nextReview,
            oldHash,
            newHash,
            newRaw,
            newManifestContent,
            manifestExists,
            manifestEntryAdded,
            changes);

        return MarkReviewedPlanResult.Ok(change);
    }

    /// <summary>Writes the article bytes first, then the manifest content the plan computed.</summary>
    public static void Apply(MarkReviewedChange change)
    {
        ArgumentNullException.ThrowIfNull(change);

        File.WriteAllBytes(change.ArticlePath, Utf8NoBom.GetBytes(change.NewArticleContent));

        var directory = Path.GetDirectoryName(change.ManifestPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(change.ManifestPath, Utf8NoBom.GetBytes(change.NewManifestContent));
    }

    private static string? ReadId(string frontMatter)
    {
        foreach (var rawLine in frontMatter.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            if (!string.Equals(line[..separator].Trim(), "id", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = Unquote(line[(separator + 1)..].Trim());
            return value.Length == 0 ? null : value;
        }

        return null;
    }

    private static void ReplaceOrAdd(List<string> lines, string key, string value, List<string> changes)
    {
        var oldValue = string.Empty;
        var replaced = false;

        for (var i = 0; i < lines.Count; i++)
        {
            var separator = lines[i].IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            if (!string.Equals(lines[i][..separator].Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            oldValue = Unquote(lines[i][(separator + 1)..].Trim());
            lines[i] = $"{key}: {value}";
            replaced = true;
            break;
        }

        if (!replaced)
        {
            lines.Add($"{key}: {value}");
        }

        changes.Add($"{key}: {(oldValue.Length == 0 ? "none" : oldValue)} -> {value}");
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }

        return value;
    }

    private static string NormalisePath(string path) => path.Trim().Replace('\\', '/');

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
