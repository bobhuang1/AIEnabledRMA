using System.Text.Json;
using System.Text.Json.Nodes;
using AIEnabledRma.Domain.Triage.Evaluation;
using AIEnabledRma.Rag.Evaluation;

namespace AIEnabledRma.Tests;

/// <summary>
/// The supported way to append a measurement, and the rule that keeps entries taken under different
/// fingerprint algorithms apart.
/// </summary>
/// <remarks>
/// The history is the only record of how a number got to where it is, so the appender is tested for
/// what it leaves alone as much as for what it adds: the entries already in the file are not rewritten,
/// and an entry it cannot place — wrong algorithm, earlier date — is refused rather than written.
/// </remarks>
public sealed class GoldenSetRecordingTests
{
    private const string SetWithOneEntry = """
        {
          "corpusFingerprintVersion": 2,
          "measurements": [
            {
              "measuredOn": "2026-12-01",
              "corpusFingerprintVersion": 2,
              "recallAt3": 0.9
            }
          ],
          "cases": []
        }
        """;

    private static readonly JsonSerializerOptions EntryJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    [Fact]
    public void An_appended_measurement_lands_after_the_ones_already_recorded()
    {
        using var file = new ScratchGoldenFile(SetWithOneEntry);

        GoldenSetRecording.Append(file.Path, Entry(measuredOn: "2026-12-08", version: 2));

        var text = File.ReadAllText(file.Path);

        // The entry already there is untouched, byte for byte: an append is an insertion, not a
        // re-serialisation of the document.
        Assert.StartsWith("{\n  \"corpusFingerprintVersion\": 2,\n  \"measurements\": [\n    {\n      \"measuredOn\": \"2026-12-01\"", text, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(text);
        var measurements = document.RootElement.GetProperty("measurements");

        Assert.Equal(2, measurements.GetArrayLength());
        Assert.Equal("2026-12-01", measurements[0].GetProperty("measuredOn").GetString());
        Assert.Equal("2026-12-08", measurements[1].GetProperty("measuredOn").GetString());

        // The properties after the array survive the insertion as well: the array is where the
        // insertion happens, and everything after it is the same text.
        Assert.Contains("\"cases\": []", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_measurements_array_gets_its_first_entry()
    {
        using var file = new ScratchGoldenFile("""
            {
              "corpusFingerprintVersion": 2,
              "measurements": [],
              "cases": []
            }
            """);

        GoldenSetRecording.Append(file.Path, Entry(measuredOn: "2026-12-08", version: 2));

        using var document = JsonDocument.Parse(File.ReadAllText(file.Path));

        Assert.Equal(1, document.RootElement.GetProperty("measurements").GetArrayLength());
    }

    [Fact]
    public void An_entry_measured_under_another_fingerprint_version_is_refused()
    {
        using var file = new ScratchGoldenFile(SetWithOneEntry);
        var before = File.ReadAllBytes(file.Path);

        var refusal = Assert.Throws<InvalidOperationException>(
            () => GoldenSetRecording.Append(file.Path, Entry(measuredOn: "2026-12-08", version: 1)));

        // The message is the part that matters: it has to name the version each side used and say
        // that nothing was written, or the next person edits the file by hand to stop the error.
        Assert.Contains("version 1", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("version 2", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("README", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was appended", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(file.Path));
    }

    [Fact]
    public void An_entry_that_predates_the_newest_measurement_is_refused()
    {
        using var file = new ScratchGoldenFile(SetWithOneEntry);
        var before = File.ReadAllBytes(file.Path);

        var refusal = Assert.Throws<InvalidOperationException>(
            () => GoldenSetRecording.Append(file.Path, Entry(measuredOn: "2026-11-30", version: 2)));

        Assert.Contains("append-only", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(file.Path));
    }

    /// <summary>
    /// A recording run writes the entry and then stops, so the acceptance tests cannot fall through
    /// into their comparisons and call it a pass.
    /// </summary>
    /// <remarks>
    /// This is the guard, not an inconvenience: a green golden-set test is the only evidence that
    /// today's score was compared with the recorded one. If Record returned, the test would either
    /// compare against the entry the run just wrote — the same measurement, so always green — or skip
    /// the comparison, and neither is a check.
    /// </remarks>
    [Fact]
    public void A_recording_run_stops_instead_of_reporting_a_pass()
    {
        using var file = new ScratchGoldenFile(SetWithOneEntry);
        var before = File.ReadAllBytes(file.Path);
        var previous = Environment.GetEnvironmentVariable(GoldenSetRecording.AppendVariable);

        Environment.SetEnvironmentVariable(GoldenSetRecording.AppendVariable, null);

        try
        {
            var stopped = Assert.Throws<RecordingRunStoppedException>(
                () => GoldenSetRecording.Record(file.Path, EntryObject("2026-12-08", 2)));

            // The message is what a person sees in place of a green run: it has to say that an entry
            // was recorded, that nothing was compared, and which variable made the run record.
            Assert.Contains(GoldenSetRecording.RecordVariable, stopped.Message, StringComparison.Ordinal);
            Assert.Contains(
                "did not compare it with the latest entry",
                stopped.Message,
                StringComparison.Ordinal);
            Assert.Contains(file.Path, stopped.Message, StringComparison.Ordinal);
            Assert.Contains("not a pass", stopped.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(GoldenSetRecording.AppendVariable, previous);
        }

        // Append was not asked for, so the history is untouched: the entry was printed, not written.
        Assert.Equal(before, File.ReadAllBytes(file.Path));
    }

    /// <summary>
    /// An appending recording run keeps the entry it measured, and still does not report a pass.
    /// </summary>
    /// <remarks>
    /// The stop says "not compared", not "not recorded": the appended entry is the result of the run,
    /// and throwing after the append is what keeps the suite from reading the run as a check.
    /// </remarks>
    [Fact]
    public void A_recording_run_that_appends_writes_the_entry_and_still_stops()
    {
        using var file = new ScratchGoldenFile(SetWithOneEntry);
        var previous = Environment.GetEnvironmentVariable(GoldenSetRecording.AppendVariable);

        Environment.SetEnvironmentVariable(GoldenSetRecording.AppendVariable, "1");

        try
        {
            Assert.Throws<RecordingRunStoppedException>(
                () => GoldenSetRecording.Record(file.Path, EntryObject("2026-12-08", 2)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(GoldenSetRecording.AppendVariable, previous);
        }

        using var document = JsonDocument.Parse(File.ReadAllText(file.Path));

        Assert.Equal(2, document.RootElement.GetProperty("measurements").GetArrayLength());

        // The entry already recorded is still first: the run added its own entry and stopped, and did
        // not edit or reorder the history on the way out.
        Assert.Equal(
            "2026-12-01",
            document.RootElement.GetProperty("measurements")[0].GetProperty("measuredOn").GetString());
        Assert.Equal(
            "2026-12-08",
            document.RootElement.GetProperty("measurements")[1].GetProperty("measuredOn").GetString());
    }

    [Fact]
    public void A_version_one_entry_is_not_comparable_and_says_why()
    {
        Assert.Null(CorpusFingerprintAlgorithm.Problem(CorpusFingerprintAlgorithm.Current));

        var old = CorpusFingerprintAlgorithm.Problem(CorpusFingerprintAlgorithm.ReadmeIncluded);

        Assert.NotNull(old);
        Assert.Contains("version 1", old!, StringComparison.Ordinal);
        Assert.Contains("README", old!, StringComparison.Ordinal);
        Assert.Contains($"version {CorpusFingerprintAlgorithm.Current}", old!, StringComparison.Ordinal);

        var unrecorded = CorpusFingerprintAlgorithm.Problem(null);

        Assert.NotNull(unrecorded);
        Assert.Contains("records no corpusFingerprintVersion", unrecorded!, StringComparison.Ordinal);
    }

    [Fact]
    public void A_scored_run_becomes_the_entry_the_file_records()
    {
        var score = new GoldenSetScore
        {
            Cases =
            [
                Case("rq-001", expected: ["kb-0001"], rank: 1, top: ["kb-0001", "kb-0002", "kb-0003"]),
                Case("rq-002", expected: ["kb-0002"], rank: 0, top: []),
                Case("rq-003", expected: [], rank: 0, top: ["kb-0009"]),
            ],
            RecallAt3 = 0.5,
            Mrr = 0.5,
            PrecisionAt3 = 0.4444444444444444,
            Rank1Rate = 0.3333333333333333,
            Floor = 0.9,
            MrrFloor = 0.8,
            PrecisionAt3Floor = 0.32,
        };

        var entry = RetrievalGoldenSet.ToMeasurement(
            score,
            "2026-12-08",
            "KnowledgeIndex, TopK 3",
            "sha256:caa7a728",
            "sha256:847edb59");

        Assert.Equal("2026-12-08", entry.MeasuredOn);
        Assert.Equal(3, entry.Cases);
        Assert.Equal(2, entry.Answerable);
        Assert.Equal(0.5, entry.RecallAt3);
        Assert.Equal(["rq-002"], entry.Misses);

        // Only answerable cases have a rank: an unanswerable one has no article to rank, and recording
        // a zero for it would read as a miss rather than as a question with no right answer.
        Assert.Equal(["rq-001", "rq-002"], entry.Ranks!.Keys.OrderBy(id => id, StringComparer.Ordinal));

        // Only a case that cited something is a false citation; abstaining is the right answer.
        Assert.Equal(1, entry.FalseCitations!["rq-003"]);
        Assert.Single(entry.FalseCitations!);

        // The version is taken from the algorithm that produced the fingerprint, not from a parameter:
        // an entry cannot claim to have been measured under a version the code is not using.
        Assert.Equal(CorpusFingerprintAlgorithm.Current, entry.CorpusFingerprintVersion);

        // And it is JSON the appender accepts, which is the only property that makes it a record.
        using var file = new ScratchGoldenFile(SetWithOneEntry);
        GoldenSetRecording.Append(file.Path, JsonSerializer.Serialize(entry, EntryJson));

        using var document = JsonDocument.Parse(File.ReadAllText(file.Path));

        Assert.Equal(2, document.RootElement.GetProperty("measurements").GetArrayLength());
    }

    [Fact]
    public void The_committed_retrieval_file_accepts_an_entry_and_keeps_every_one_already_there()
    {
        var source = Path.Combine(RepositoryRoot(), "eval", "retrieval-golden.json");
        var original = File.ReadAllText(source);

        // The date is read from the file rather than written here: the appender refuses an entry older
        // than the newest one, so a fixed date goes stale the first time a measurement is recorded and
        // the test then fails about the calendar instead of about the insertion it is checking.
        var newest = JsonNode.Parse(original)!["measurements"]!.AsArray()[^1]!["measuredOn"]!.GetValue<string>();
        var measuredOn = DateOnly
            .ParseExact(newest, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            .AddDays(1)
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        using var file = new ScratchGoldenFile(original);

        var entry = RetrievalGoldenSet.ToMeasurement(
            new GoldenSetScore
            {
                Cases =
                [
                    Case("rq-001", expected: ["kb-0001"], rank: 1, top: ["kb-0001"]),
                ],
                RecallAt3 = 1d,
                Mrr = 1d,
                PrecisionAt3 = 0.3333333333333333,
                Rank1Rate = 1d,
                Floor = 0.9,
                MrrFloor = 0.8,
                PrecisionAt3Floor = 0.32,
            },
            measuredOn,
            "the recording path under test",
            "sha256:caa7a728",
            "sha256:847edb59");

        GoldenSetRecording.Append(file.Path, JsonSerializer.Serialize(entry, EntryJson));

        var updated = JsonNode.Parse(File.ReadAllText(file.Path))!;
        var before = JsonNode.Parse(original)!;
        var measurements = updated["measurements"]!.AsArray();

        Assert.Equal(before["measurements"]!.AsArray().Count + 1, measurements.Count);
        Assert.Equal(
            measuredOn,
            measurements[^1]!["measuredOn"]!.GetValue<string>());

        // Removing the entry the run added has to give back the committed document exactly: if the
        // insertion reformatted or reordered anything, a one-entry diff would read as a rewrite of
        // the history and no reviewer could see what actually changed.
        measurements.RemoveAt(measurements.Count - 1);

        Assert.True(
            JsonNode.DeepEquals(before, updated),
            "the committed file is not what the appender left once the new entry is removed");
    }

    /// <summary>Walks up to the directory that holds the solution, as the other document tests do.</summary>
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !(Directory.Exists(Path.Combine(directory.FullName, "knowledge-base"))
                    && File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx"))))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return directory!.FullName;
    }

    private static string Entry(string measuredOn, int version) =>
        JsonSerializer.Serialize(EntryObject(measuredOn, version), EntryJson);

    private static Measurement EntryObject(string measuredOn, int version) =>
        new() { MeasuredOn = measuredOn, CorpusFingerprintVersion = version, RecallAt3 = 0.9 };

    private static GoldenSetCaseScore Case(string id, string[] expected, int rank, string[] top) => new()
    {
        Case = new GoldenSetCase { Id = id, Question = $"question {id}", Expected = expected },
        Rank = rank,
        Top = top,
    };

    private sealed record Measurement
    {
        public required string MeasuredOn { get; init; }

        public required int CorpusFingerprintVersion { get; init; }

        public required double RecallAt3 { get; init; }
    }

    private sealed class ScratchGoldenFile : IDisposable
    {
        private readonly string _directory =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "golden-record-" + Guid.NewGuid().ToString("N"));

        public ScratchGoldenFile(string content)
        {
            Directory.CreateDirectory(_directory);
            Path = System.IO.Path.Combine(_directory, "golden.json");

            // A golden file is JSON with LF endings, and the append is asserted byte for byte. The
            // content arrives as a raw string literal, which carries the line endings of this source
            // file: a Windows checkout would hand the fixture CRLF and fail the expected "\n".
            File.WriteAllText(Path, content.ReplaceLineEndings("\n"));
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
