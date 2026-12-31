using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AIEnabledRma.Domain.Cases;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Privacy;
using AIEnabledRma.Rag.Knowledge;
using AIEnabledRma.Rag.Store;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIEnabledRma.Rag.Cases;

/// <summary>Per-case outcome of preparation. Counts and kinds only, never values.</summary>
public sealed record CaseReport
{
    /// <summary>Opaque key derived from the CRM record id; not the case number.</summary>
    public required string CaseKey { get; init; }

    public required string Outcome { get; init; }

    public IReadOnlyDictionary<string, int> Redactions { get; init; } = new Dictionary<string, int>();

    /// <summary>Kinds of identifier still present after redaction (why it was quarantined).</summary>
    public IReadOnlyList<string> Residual { get; init; } = [];
}

public sealed record CaseIngestionReport
{
    public required string Source { get; init; }

    public int Read { get; init; }

    public int NotEligible { get; init; }

    public int Prepared { get; init; }

    public int Quarantined { get; init; }

    /// <summary>Prepared cases that were not approved for this publish and were not indexed.</summary>
    public int AwaitingApproval { get; init; }

    /// <summary>Approval keys that matched no prepared case in this run (for example a quarantined key).</summary>
    public int UnknownApprovalKeys { get; init; }

    public IReadOnlyList<CaseReport> Cases { get; init; } = [];

    public KbIngestReport? Published { get; init; }
}

public static class CaseOutcomes
{
    public const string Prepared = "prepared";
    public const string AwaitingApproval = "awaiting-approval";
    public const string NotEligible = "not-eligible";
    public const string Quarantined = "quarantined";
}

/// <summary>
/// Turns resolved CRM cases into redacted troubleshooting knowledge (plan P6).
/// </summary>
/// <remarks>
/// For each case: only resolved cases with a resolution are used; e-mail header lines and
/// signature blocks are removed; names from greetings, sign-offs and agent labels are collected
/// and redacted everywhere in the case, together with everything the <see cref="IPiiRedactor"/>
/// recognises. A verification pass then looks for anything identifying that survived (an
/// address, a long digit run, an "@", a case number). A case that fails it is quarantined, not
/// indexed: the pipeline fails closed. The redacted fields become symptom / diagnosis /
/// resolution sections, chunked and published as <c>crm_case</c> documents whose citation reads
/// "Resolved case (product, month)".
/// </remarks>
public sealed partial class CaseIngestionPipeline(
    PgVectorKnowledgeStore store,
    ChunkingOptions? chunking = null,
    ILogger<CaseIngestionPipeline>? logger = null,
    IPiiRedactor? redactor = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<CaseIngestionPipeline>.Instance;
    private readonly IPiiRedactor _redactor = redactor ?? new PiiRedactor();

    public const string WatermarkKey = "case_watermark";

    /// <summary>The last run's report (counts and opaque keys only), for the operator view.</summary>
    public const string LastReportKey = "case_report:last";

    [GeneratedRegex(@"^\s*(?:from|to|cc|bcc|sent|date|subject|reply-to)\s*:.*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex HeaderLineRegex();

    // A signature delimiter ("--" or "-- ") and everything after it up to a blank line.
    [GeneratedRegex(@"^--\s*$[\s\S]*?(?:\n\s*\n|\z)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SignatureRegex();

    [GeneratedRegex(@"^(?:On .{0,80} wrote:|Sent from my .*)$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex QuotedReplyRegex();

    [GeneratedRegex(@"\b(?:Hi|Hello|Dear|Hey|Thanks|Thank you|Regards|Cheers|Sincerely|Best)[,!]?[ \t]+(?<name>[A-Z][a-z'\-]+(?:[ \t]+[A-Z][a-z'\-]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex GreetingNameRegex();

    [GeneratedRegex(@"(?m)\b(?i:agent|technician|engineer|tech|rep|representative|assigned to|owner|caller|contact|customer|spoke (?:to|with)|called)\b[ \t]*[:\-]?[ \t]*(?<name>[A-Z][a-z'\-]+(?:[ \t]+[A-Z][a-z'\-]+)?)")]
    private static partial Regex LabelledNameRegex();

    [GeneratedRegex(@"\d{6,}", RegexOptions.CultureInvariant)]
    private static partial Regex LongDigitRunRegex();

    [GeneratedRegex(@"\b(?:case|ticket|incident|order|cas|inc)[ \t]*(?:no\.?|number|#|id)?[ \t]*[:#\-]?[ \t]*[A-Z]{0,4}-?\d{3,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResidualReferenceRegex();

    /// <summary>Words that look like names after a greeting but are not.</summary>
    private static readonly HashSet<string> NotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Team", "Support", "Customer", "Sir", "Madam", "All", "There", "Again", "Unit", "Device", "The", "Our", "Your",
        "For", "Very", "Much", "Service", "Desk", "Help", "Helpdesk",
    };

    /// <summary>Prepares one case. Pure: no I/O.</summary>
    public (KbDocumentInput? Document, CaseReport Report) Prepare(SupportCase supportCase, string reviewedBy, DateOnly reviewedAt)
    {
        ArgumentNullException.ThrowIfNull(supportCase);
        var key = CaseKey(supportCase.SourceRecordId);

        if (!supportCase.IsResolvedWithResolution)
        {
            return (null, new CaseReport { CaseKey = key, Outcome = CaseOutcomes.NotEligible });
        }

        var removed = new Dictionary<string, int>(StringComparer.Ordinal);
        var sanitiserTimedOut = false;

        string PrePass(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            var result = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            result = Strip(result, SignatureRegex(), "Signature", removed);
            result = Strip(result, HeaderLineRegex(), "Header", removed);
            result = Strip(result, QuotedReplyRegex(), "Header", removed);

            // The case text is the customer's, not this repository's. An article is reviewed before it
            // is served and still goes through this pass, because the model cannot tell an instruction
            // from a paragraph; a case note is not reviewed at all, and the import is the first place
            // text nobody here wrote reaches the index. The same pass runs, and lines that address the
            // model are neutralised rather than indexed.
            var sanitised = ArticleSanitizer.Sanitise(result);

            if (sanitised.TimedOut)
            {
                // Fail closed: a pass that ran out of time cannot say what is in the text, so the case
                // is quarantined below rather than indexed with a field missing.
                sanitiserTimedOut = true;
                return string.Empty;
            }

            if (sanitised.InstructionLikeCount > 0)
            {
                removed["Instruction"] = removed.GetValueOrDefault("Instruction") + sanitised.InstructionLikeCount;
            }

            return sanitised.Body.Trim();
        }

        var title = PrePass(supportCase.Title);
        var description = PrePass(supportCase.Description);
        var notes = supportCase.Notes.Select(PrePass).Where(n => n.Length > 0).ToList();
        var resolution = PrePass(supportCase.Resolution);
        var all = string.Join("\n", new[] { title, description, resolution }.Concat(notes));

        // Names a case reveals about itself: greeted, signed off, or labelled (agent, caller).
        // They are redacted everywhere in the case, not only where they were found.
        var names = GreetingNameRegex().Matches(all).Concat(LabelledNameRegex().Matches(all))
            .Select(m => m.Groups["name"].Value.Trim())
            .SelectMany(n => new[] { n }.Concat(n.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Where(n => n.Length >= 3 && !NotNames.Contains(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var protectedValues = string.IsNullOrWhiteSpace(supportCase.Product) ? [] : new[] { supportCase.Product };
        var session = _redactor.BeginSession(names, protectedValues);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        string RedactPart(string text)
        {
            var redacted = session.Redact(text);
            foreach (var (kind, count) in redacted.Counts)
            {
                counts[kind] = counts.GetValueOrDefault(kind) + count;
            }

            return redacted.Text;
        }

        var symptom = RedactPart(string.Join("\n\n", new[] { title, description }.Where(t => t.Length > 0)));
        var diagnosis = RedactPart(string.Join("\n\n", notes));
        var fix = RedactPart(resolution);
        foreach (var (kind, count) in removed)
        {
            counts[kind] = count;
        }

        // Verification: anything identifying that survived means the case is not indexed.
        var prepared = string.Join("\n", symptom, diagnosis, fix);
        var residual = new List<string>();
        if (session.ContainsIdentifiers(prepared))
        {
            residual.Add("Identifier");
        }

        if (names.Any(n => prepared.Contains(n, StringComparison.OrdinalIgnoreCase)))
        {
            residual.Add("Name");
        }

        var withoutProduct = protectedValues.Aggregate(prepared, (text, value) => text.Replace(value, " ", StringComparison.OrdinalIgnoreCase));
        if (withoutProduct.Contains('@'))
        {
            residual.Add("AtSign");
        }

        if (LongDigitRunRegex().IsMatch(withoutProduct))
        {
            residual.Add("DigitRun");
        }

        if (ResidualReferenceRegex().IsMatch(withoutProduct))
        {
            residual.Add("Reference");
        }

        if (sanitiserTimedOut)
        {
            residual.Add("SanitiserTimeout");
        }

        if (residual.Count > 0)
        {
            return (null, new CaseReport { CaseKey = key, Outcome = CaseOutcomes.Quarantined, Redactions = counts, Residual = residual.Distinct().ToList() });
        }

        var month = (supportCase.ClosedOn ?? supportCase.ModifiedOn).ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var product = string.IsNullOrWhiteSpace(supportCase.Product) ? "general" : supportCase.Product.Trim();
        var docTitle = "Resolved case: " + FirstLine(symptom);
        var sections = new List<(string Heading, string Text)>
        {
            ("Symptom", symptom),
            ("Diagnosis", diagnosis),
            ("Resolution", fix),
        };

        var document = new KbDocumentInput
        {
            SourceId = key,
            Kind = KbKinds.CrmCase,
            Title = docTitle,
            Category = "resolved-case",
            ProductScope = string.IsNullOrWhiteSpace(supportCase.Product) ? ["*"] : [product],
            ReviewedBy = reviewedBy,
            ReviewedAt = reviewedAt,
            CitationLabel = $"Resolved case ({product}, {month})",
            ContentHash = Hash(string.Join("\n", product, month, symptom, diagnosis, fix)),
            Chunks = MarkdownChunker.ChunkSections(docTitle, sections, chunking),
        };

        return (document, new CaseReport { CaseKey = key, Outcome = CaseOutcomes.Prepared, Redactions = counts });
    }

    /// <summary>
    /// Splits prepared cases into those an operator approved and those still awaiting approval.
    /// Only approved documents may enter the store; a quarantined, not-eligible or unknown key is
    /// not a prepared case, so it is counted as unknown and never published.
    /// </summary>
    public static CaseApprovalResult ApplyApprovals(
        IReadOnlyList<CaseReport> reports,
        IReadOnlyDictionary<string, KbDocumentInput> ready,
        IReadOnlyCollection<string> approvedCaseKeys)
    {
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(ready);
        ArgumentNullException.ThrowIfNull(approvedCaseKeys);

        var approvals = approvedCaseKeys
            .Select(key => key.Trim())
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        var approved = ready
            .Where(pair => approvals.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        var marked = reports
            .Select(report => report.Outcome == CaseOutcomes.Prepared && !approved.ContainsKey(report.CaseKey)
                ? report with { Outcome = CaseOutcomes.AwaitingApproval }
                : report)
            .ToList();

        var unknown = approvals.Count(key => !ready.ContainsKey(key));
        var awaiting = ready.Keys.Count(key => !approved.ContainsKey(key));

        return new CaseApprovalResult(approved, marked, awaiting, unknown);
    }

    /// <summary>
    /// Reads cases modified since the stored watermark, prepares them and, when
    /// <paramref name="publish"/> is set, merges the approved cases into the active <c>crm_case</c>
    /// generation. A dry run (the default) only reports: counts per kind per case and the quarantine
    /// list. Publishing needs the opaque case keys a person approved from the dry-run report; the
    /// watermark does not move while any prepared case still awaits approval, so the next run sees
    /// it again rather than skipping it.
    /// </summary>
    public async Task<CaseIngestionReport> RunAsync(
        ICaseSource source,
        bool publish,
        string reviewedBy,
        DateOnly today,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? approvedCaseKeys = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (publish && string.IsNullOrWhiteSpace(reviewedBy))
        {
            throw new ArgumentException("Publishing needs the name of the person who reviewed the dry-run sample.", nameof(reviewedBy));
        }

        if (publish && approvedCaseKeys is null)
        {
            throw new ArgumentException(
                "Publishing needs the approved case keys from the dry-run report: pass the opaque case keys a person approved.",
                nameof(approvedCaseKeys));
        }

        var watermarkText = await store.GetMetaAsync(WatermarkKey, cancellationToken);
        DateTimeOffset? watermark = watermarkText is null ? null : DateTimeOffset.Parse(watermarkText, CultureInfo.InvariantCulture);

        var reports = new List<CaseReport>();
        var ready = new Dictionary<string, KbDocumentInput>(StringComparer.Ordinal);
        var withdrawn = new HashSet<string>(StringComparer.Ordinal);
        var newest = watermark;
        var read = 0;

        await foreach (var supportCase in source.ReadModifiedSinceAsync(watermark, cancellationToken))
        {
            read++;
            newest = newest is null || supportCase.ModifiedOn > newest ? supportCase.ModifiedOn : newest;

            var (document, report) = Prepare(supportCase, reviewedBy, today);
            reports.Add(report);

            if (document is null)
            {
                // Reopened or failed verification: if an earlier version is indexed, it comes out.
                withdrawn.Add(report.CaseKey);
            }
            else
            {
                ready[document.SourceId] = document;
            }
        }

        var quarantined = reports.Count(r => r.Outcome == CaseOutcomes.Quarantined);
        var approval = publish
            ? ApplyApprovals(reports, ready, approvedCaseKeys!)
            : new CaseApprovalResult(ready, reports, 0, 0);
        reports = approval.Reports.ToList();
        ready = approval.Approved.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        _logger.LogInformation(
            "Case ingestion from {Source}: {Read} read, {Prepared} prepared, {Awaiting} awaiting approval, {Quarantined} quarantined, publish={Publish}.",
            source.Name, read, ready.Count, approval.AwaitingApproval, quarantined, publish);

        KbIngestReport? published = null;
        if (publish)
        {
            var existing = await store.LoadActiveDocumentsAsync(KbKinds.CrmCase, cancellationToken);
            var merged = existing
                .Where(d => !withdrawn.Contains(d.SourceId) && !ready.ContainsKey(d.SourceId))
                .Concat(ready.Values)
                .OrderBy(d => d.SourceId, StringComparer.Ordinal)
                .ToList();

            published = await store.IngestAsync(KbKinds.CrmCase, merged, cancellationToken);

            // An unapproved prepared case must be offered again: moving the watermark past it would
            // drop it from the next run without ever indexing it.
            if (published.Activated && approval.AwaitingApproval == 0 && newest is { } stamp)
            {
                await store.SetMetaAsync(WatermarkKey, stamp.ToString("O", CultureInfo.InvariantCulture), cancellationToken);
            }
        }

        var finished = new CaseIngestionReport
        {
            Source = source.Name,
            Read = read,
            NotEligible = reports.Count(r => r.Outcome == CaseOutcomes.NotEligible),
            Prepared = ready.Count,
            Quarantined = quarantined,
            AwaitingApproval = approval.AwaitingApproval,
            UnknownApprovalKeys = approval.UnknownApprovalKeys,
            Cases = reports,
            Published = published,
        };

        await store.SetMetaAsync(LastReportKey, System.Text.Json.JsonSerializer.Serialize(finished), cancellationToken);
        return finished;
    }

    public static string CaseKey(string sourceRecordId) =>
        "case-" + Hash("case:" + sourceRecordId)[..16];

    private static string Strip(string text, Regex regex, string kind, Dictionary<string, int> counts)
    {
        var found = 0;
        var result = regex.Replace(text, _ =>
        {
            found++;
            return "\n";
        });

        if (found > 0)
        {
            counts[kind] = counts.GetValueOrDefault(kind) + found;
        }

        return result;
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "untitled";
        return line.Length <= 120 ? line : line[..120];
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

/// <summary>What approval did to one publish run: the documents that may enter the store and the report.</summary>
public sealed record CaseApprovalResult(
    IReadOnlyDictionary<string, KbDocumentInput> Approved,
    IReadOnlyList<CaseReport> Reports,
    int AwaitingApproval,
    int UnknownApprovalKeys);
