using System.Text.Json;
using AIEnabledRma.Data;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Operations;
using AIEnabledRma.Domain.Triage;
using AIEnabledRma.Tools.DbAdmin;
using Microsoft.EntityFrameworkCore;

namespace AIEnabledRma.Tests;

/// <summary>
/// `DbAdmin request-timeline` joins one request id to the stored audit rows that carry it, so an
/// operator can see what one request did across triage refusals and MCP tool calls. The shape of the
/// lines and the ordering are pinned here, and a live test proves the read goes to both tables and
/// filters by the id rather than listing the newest rows.
/// </summary>
public sealed class DbAdminRequestTimelineTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    private readonly LiveDatabase _database = new("rma_timeline", MigrateTemplate);

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    private static Task MigrateTemplate(RmaDbContext db) => db.Database.MigrateAsync(Ct);

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public void The_timeline_names_the_id_the_sources_and_when_no_rows_exist()
    {
        var empty = new RequestTimeline("request-001", []);

        Assert.Equal(
        [
            "Request timeline for request-001 (oldest first):",
            "Sources: triage_refusals (model-side refusals) and mcp_tool_calls (MCP audit rows). "
                + "Model calls are not stored separately.",
            string.Empty,
            "  (none)",
        ],
            RequestTimelineReport.Format(empty));
        Assert.Equal("No stored audit rows carry this request id.", RequestTimelineReport.Summary(empty));
    }

    [Fact]
    public void A_row_names_its_source_and_the_fields_an_operator_needs()
    {
        var timeline = new RequestTimeline(
            "request-001",
            [
                new RequestTimelineEntry(
                    BaseTime.AddSeconds(5),
                    RequestTimelineReport.RefusalSource,
                    "reason off-topic; statement \"where is my order\""),
                new RequestTimelineEntry(
                    BaseTime.AddSeconds(9),
                    RequestTimelineReport.McpSource,
                    "tool find_device by support-agent: refused, 0 result(s), 12 ms; reason checking ownership"),
            ]);

        Assert.Equal(
        [
            "Request timeline for request-001 (oldest first):",
            "Sources: triage_refusals (model-side refusals) and mcp_tool_calls (MCP audit rows). "
                + "Model calls are not stored separately.",
            string.Empty,
            "  2026-12-24 10:00:05Z  refusal   reason off-topic; statement \"where is my order\"",
            "  2026-12-24 10:00:09Z  mcp       tool find_device by support-agent: refused, 0 result(s), 12 ms; reason checking ownership",
        ],
            RequestTimelineReport.Format(timeline));
        Assert.Equal(
            "2 audit row(s) for this request id; this command only reads them.",
            RequestTimelineReport.Summary(timeline));
    }

    [Fact]
    public void The_json_view_keeps_the_id_and_the_ordered_entries()
    {
        var empty = RequestTimelineReport.ToJson(new RequestTimeline("request-001", []));
        using (var document = JsonDocument.Parse(empty))
        {
            Assert.Equal("request-001", document.RootElement.GetProperty("request_id").GetString());
            Assert.Equal(0, document.RootElement.GetProperty("entries").GetArrayLength());
        }

        var timeline = new RequestTimeline(
            "request-001",
            [
                new RequestTimelineEntry(
                    BaseTime.AddSeconds(5),
                    RequestTimelineReport.RefusalSource,
                    "reason off-topic; statement \"where is my order\""),
                new RequestTimelineEntry(
                    BaseTime.AddSeconds(9),
                    RequestTimelineReport.McpSource,
                    "tool find_device by support-agent: refused, 0 result(s), 12 ms; reason checking ownership"),
            ]);

        // One line, like `stats --json`: a line-based collector reads one request as one record.
        var json = RequestTimelineReport.ToJson(timeline);
        Assert.DoesNotContain('\n', json);

        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("request-001", parsed.RootElement.GetProperty("request_id").GetString());
        var entries = parsed.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("2026-12-24T10:00:05Z", entries[0].GetProperty("at").GetString());
        Assert.Equal("refusal", entries[0].GetProperty("source").GetString());
        Assert.Equal(
            "reason off-topic; statement \"where is my order\"",
            entries[0].GetProperty("summary").GetString());
        Assert.Equal("2026-12-24T10:00:09Z", entries[1].GetProperty("at").GetString());
        Assert.Equal("mcp", entries[1].GetProperty("source").GetString());
    }

    [Fact]
    public void An_id_must_match_the_accepted_request_id_shape()
    {
        Assert.True(RequestId.IsAccepted("request-001"));
        Assert.False(RequestId.IsAccepted("bad/id"));
        Assert.False(RequestId.IsAccepted("short"));
        Assert.False(RequestId.IsAccepted(new string('a', 65)));
        Assert.False(RequestId.IsAccepted(null));
        // \z, not $: a trailing newline must not make an id acceptable.
        Assert.False(RequestId.IsAccepted("request-001\n"));
    }

    [Fact]
    public void The_command_line_accepts_the_id_and_json_in_any_order_and_refuses_bad_flags()
    {
        var plain = RequestTimelineReport.ParseArguments(["request-001"]);
        Assert.Equal("request-001", plain.RequestId);
        Assert.False(plain.AsJson);
        Assert.Null(plain.Error);

        var jsonAfter = RequestTimelineReport.ParseArguments(["request-001", "--json"]);
        Assert.Equal("request-001", jsonAfter.RequestId);
        Assert.True(jsonAfter.AsJson);
        Assert.Null(jsonAfter.Error);

        var jsonBefore = RequestTimelineReport.ParseArguments(["--json", "request-001"]);
        Assert.Equal("request-001", jsonBefore.RequestId);
        Assert.True(jsonBefore.AsJson);
        Assert.Null(jsonBefore.Error);

        var trimmed = RequestTimelineReport.ParseArguments(["  request-001  "]);
        Assert.Equal("request-001", trimmed.RequestId);

        // A mistyped flag exits 2 and prints the text report for nobody to parse.
        var mistyped = RequestTimelineReport.ParseArguments(["request-001", "--jsn"]);
        Assert.Null(mistyped.RequestId);
        Assert.Contains("does not understand '--jsn'", mistyped.Error, StringComparison.Ordinal);

        var missing = RequestTimelineReport.ParseArguments([]);
        Assert.Contains("needs exactly one request id", missing.Error, StringComparison.Ordinal);

        var extra = RequestTimelineReport.ParseArguments(["request-001", "request-002"]);
        Assert.Contains("needs exactly one request id", extra.Error, StringComparison.Ordinal);

        var badId = RequestTimelineReport.ParseArguments(["bad/id"]);
        Assert.Null(badId.RequestId);
        Assert.Contains("is not an accepted request id", badId.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reader_merges_both_tables_in_time_order_and_ignores_other_requests()
    {
        const string requestId = "request-001";

        await using (var seed = _database.CreateContext())
        {
            // Inserted newest first so the ordering cannot be the insertion order.
            seed.McpToolCalls.Add(new McpToolCall
            {
                Id = Guid.NewGuid(),
                Tool = "find_device",
                Caller = "support-agent",
                ArgumentHashes = "serial:abc123",
                Reason = "checking ownership",
                ResultCount = 0,
                LatencyMs = 12,
                Refused = true,
                RequestId = requestId,
                AtUtc = BaseTime.AddMinutes(2),
            });

            seed.TriageRefusals.Add(new TriageRefusal
            {
                Id = Guid.NewGuid(),
                AtUtc = BaseTime.AddMinutes(1),
                Reason = "off-topic",
                Statement = "where is my order",
                RequestId = requestId,
            });

            // Different id and no id: neither belongs to this timeline.
            seed.TriageRefusals.AddRange(
                new TriageRefusal
                {
                    Id = Guid.NewGuid(),
                    AtUtc = BaseTime.AddMinutes(3),
                    Reason = "off-topic",
                    Statement = "another request",
                    RequestId = "request-002",
                },
                new TriageRefusal
                {
                    Id = Guid.NewGuid(),
                    AtUtc = BaseTime.AddMinutes(4),
                    Reason = "off-topic",
                    Statement = "no request id",
                    RequestId = null,
                });

            await seed.SaveChangesAsync(Ct);
        }

        await using var db = _database.CreateContext();
        var timeline = await RequestTimelineReport.ReadAsync(db, requestId, Ct);

        Assert.Equal(requestId, timeline.RequestId);
        Assert.Equal(
        [
            "  2026-12-24 10:01:00Z  refusal   reason off-topic; statement \"where is my order\"",
            "  2026-12-24 10:02:00Z  mcp       tool find_device by support-agent: refused, 0 result(s), 12 ms; reason checking ownership",
        ],
            RequestTimelineReport.Format(timeline).Skip(3).ToArray());

        await Assert.ThrowsAsync<ArgumentException>(
            () => RequestTimelineReport.ReadAsync(db, "bad/id", Ct));
    }
}
