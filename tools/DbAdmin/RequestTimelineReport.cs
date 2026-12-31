using System.Globalization;
using System.Text.Json.Nodes;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Tools.DbAdmin;

/// <summary>One stored audit row that carries a request id, normalised for one timeline view.</summary>
public sealed record RequestTimelineEntry(DateTimeOffset AtUtc, string Source, string Summary);

/// <summary>
/// What a `request-timeline` run read: every stored audit row that names one request id, oldest
/// first, and the id it was asked about.
/// </summary>
public sealed record RequestTimeline(string RequestId, IReadOnlyList<RequestTimelineEntry> Entries);

/// <summary>
/// The parsed arguments of `DbAdmin request-timeline`: one accepted request id, an optional JSON
/// flag, or the message that explains a bad command line.
/// </summary>
public sealed record RequestTimelineOptions(string? RequestId, bool AsJson, string? Error);

/// <summary>
/// What `DbAdmin request-timeline` prints, kept out of the top-level program so a test can pin it.
/// </summary>
/// <remarks>
/// A request id now sits on the rows an operator joins by hand, and the two tables that carry one
/// are <c>triage_refusals</c> (a question the scope guard refused) and <c>mcp_tool_calls</c> (one
/// audited agent tool call). Model calls themselves are not stored as rows: the refusal row is the
/// model-side trail, and the host's log lines hold the call details the id also joins to.
///
/// The view only reads. A timeline that could change a row would be a mutation behind a read-only
/// command, and an audit trail is only worth keeping if reading it is safe.
/// </remarks>
public static class RequestTimelineReport
{
    public const string RefusalSource = "refusal";

    public const string McpSource = "mcp";

    private const int StatementWidth = 90;

    private const int ReasonWidth = 60;

    /// <summary>
    /// Parses the arguments after the command name. `--json` may come before or after the id, any
    /// other `--` flag is refused so a typo cannot silently produce the text view, and the id must
    /// be one that <see cref="RequestId.IsAccepted"/> accepts.
    /// </summary>
    public static RequestTimelineOptions ParseArguments(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var asJson = false;
        var positional = new List<string>();

        foreach (var arg in args)
        {
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                asJson = true;
                continue;
            }

            // A mistyped flag must not fall back to the text report: a script that asked for JSON
            // and got padded lines parses nothing.
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                return new(
                    null,
                    false,
                    $"request-timeline does not understand '{arg}'. Use --json for the rows as one object, or nothing for the text view.");
            }

            positional.Add(arg);
        }

        if (positional.Count != 1)
        {
            return new(
                null,
                false,
                "request-timeline needs exactly one request id, for example "
                + "`DbAdmin request-timeline 8f3c2a91 [--json]`. It prints triage refusals and MCP audit rows for that id.");
        }

        var requestId = positional[0].Trim();
        if (!RequestId.IsAccepted(requestId))
        {
            return new(
                null,
                false,
                $"request-timeline: '{positional[0]}' is not an accepted request id "
                + "(8 to 64 characters from letters, digits, '.', '_' or '-').");
        }

        return new(requestId, asJson, null);
    }

    public static async Task<RequestTimeline> ReadAsync(
        RmaDbContext db,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!RequestId.IsAccepted(requestId))
        {
            throw new ArgumentException(
                "A request id is 8 to 64 characters from letters, digits, '.', '_' or '-'.",
                nameof(requestId));
        }

        var refusals = await db.TriageRefusals
            .AsNoTracking()
            .Where(refusal => refusal.RequestId == requestId)
            .Select(refusal => new { refusal.AtUtc, refusal.Reason, refusal.Statement })
            .ToListAsync(cancellationToken);

        var calls = await db.McpToolCalls
            .AsNoTracking()
            .Where(call => call.RequestId == requestId)
            .Select(call => new
            {
                call.AtUtc,
                call.Tool,
                call.Caller,
                call.Refused,
                call.Reason,
                call.ResultCount,
                call.LatencyMs,
            })
            .ToListAsync(cancellationToken);

        var entries = new List<RequestTimelineEntry>(refusals.Count + calls.Count);

        foreach (var refusal in refusals)
        {
            entries.Add(new RequestTimelineEntry(
                refusal.AtUtc,
                RefusalSource,
                $"reason {Fit(refusal.Reason, ReasonWidth)}; statement \"{Fit(refusal.Statement, StatementWidth)}\""));
        }

        foreach (var call in calls)
        {
            var reason = string.IsNullOrWhiteSpace(call.Reason)
                ? string.Empty
                : $"; reason {Fit(call.Reason!, ReasonWidth)}";

            entries.Add(new RequestTimelineEntry(
                call.AtUtc,
                McpSource,
                $"tool {call.Tool} by {call.Caller}: {(call.Refused ? "refused" : "ok")}, "
                + $"{call.ResultCount} result(s), {call.LatencyMs} ms{reason}"));
        }

        var ordered = entries
            .OrderBy(entry => entry.AtUtc)
            .ThenBy(entry => entry.Source, StringComparer.Ordinal)
            .ThenBy(entry => entry.Summary, StringComparer.Ordinal)
            .ToList();

        return new RequestTimeline(requestId, ordered);
    }

    public static IReadOnlyList<string> Format(RequestTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);

        var lines = new List<string>
        {
            $"Request timeline for {timeline.RequestId} (oldest first):",
            "Sources: triage_refusals (model-side refusals) and mcp_tool_calls (MCP audit rows). "
                + "Model calls are not stored separately.",
            string.Empty,
        };

        if (timeline.Entries.Count == 0)
        {
            lines.Add("  (none)");
            return lines;
        }

        foreach (var entry in timeline.Entries)
        {
            lines.Add(
                $"  {entry.AtUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z  {entry.Source,-8}  {entry.Summary}");
        }

        return lines;
    }

    public static string Summary(RequestTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);

        return timeline.Entries.Count == 0
            ? "No stored audit rows carry this request id."
            : $"{timeline.Entries.Count} audit row(s) for this request id; this command only reads them.";
    }

    /// <summary>
    /// The same timeline as one JSON object, for a script or a dashboard. Compact and single-line
    /// like <c>stats --json</c>, with the entries oldest first as they are printed.
    /// </summary>
    public static string ToJson(RequestTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);

        var entries = new JsonArray();
        foreach (var entry in timeline.Entries)
        {
            entries.Add(new JsonObject
            {
                ["at"] = entry.AtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["source"] = entry.Source,
                ["summary"] = entry.Summary,
            });
        }

        return new JsonObject
        {
            ["request_id"] = timeline.RequestId,
            ["entries"] = entries,
        }.ToJsonString();
    }

    private static string Fit(string value, int width)
    {
        var single = value.ReplaceLineEndings(" ").Trim();

        return single.Length <= width ? single : string.Concat(single.AsSpan(0, width - 1), "…");
    }
}
