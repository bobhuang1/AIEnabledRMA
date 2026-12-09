using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AIEnabledRma.Domain.Triage.Evaluation;

namespace AIEnabledRma.Rag.Evaluation;

/// <summary>
/// The supported way to record a golden-set measurement: the eval run that measures a set writes the
/// entry itself, and appends it to the file when asked, instead of a person assembling JSON from a
/// test log.
/// </summary>
/// <remarks>
/// The numbers, the per-case ranks and the corpus hashes come from the same
/// <see cref="RetrievalGoldenSet.ScoreAsync"/> and <c>TriageGoldenSet.ScoreAsync</c> calls the
/// acceptance test makes, so a recorded entry and a checked entry cannot disagree about how they were
/// produced. A recording run does not compare against the latest entry — that comparison is what a
/// changed measurement fails — and prints the entry it wrote, which is what a reviewer reads in the
/// diff. It then stops with <see cref="RecordingRunStoppedException"/>: recording is not a check, so a
/// run that recorded must not come back green, and a green acceptance test is the only evidence that
/// the comparison ran.
/// </remarks>
public static class GoldenSetRecording
{
    /// <summary>Set to any value but "0" to make an eval run record instead of compare.</summary>
    public const string RecordVariable = "GOLDEN_MEASUREMENT_RECORD";

    /// <summary>Set to any value but "0" to append the recorded entry to the golden file.</summary>
    public const string AppendVariable = "GOLDEN_MEASUREMENT_APPEND";

    /// <summary>Overrides the entry's <c>measuredOn</c>; defaults to today in UTC.</summary>
    public const string DateVariable = "GOLDEN_MEASUREMENT_DATE";

    /// <summary>Overrides the entry's <c>index</c> description of what did the retrieving.</summary>
    public const string IndexVariable = "GOLDEN_MEASUREMENT_INDEX";

    /// <summary>Sets the entry's <c>notes</c>: why the number moved, if it did.</summary>
    public const string NotesVariable = "GOLDEN_MEASUREMENT_NOTES";

    /// <summary>Writes the entry to this path as well, so a wrapper can show it without the test log.</summary>
    public const string OutputVariable = "GOLDEN_MEASUREMENT_OUT";

    private static readonly JsonSerializerOptions EntryJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Whether this run was asked to record rather than to compare.</summary>
    public static bool Requested => Flag(RecordVariable);

    /// <summary>Whether the recorded entry is also appended to the golden file.</summary>
    public static bool AppendRequested => Flag(AppendVariable);

    /// <summary>The date to record, in <c>yyyy-MM-dd</c>: the override, or today in UTC.</summary>
    public static string MeasuredOn =>
        Environment.GetEnvironmentVariable(DateVariable) is { Length: > 0 } value
            ? value
            : DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The index description to record: the override, or what the latest entry recorded.</summary>
    /// <remarks>
    /// The last description is the honest default: recording a run reproduces the configuration the
    /// history already names unless the person recording says otherwise.
    /// </remarks>
    public static string? Index(string? fallback) =>
        Environment.GetEnvironmentVariable(IndexVariable) is { Length: > 0 } value ? value : fallback;

    /// <summary>The notes to record, so the reason a number moved is in the entry and not only in a chat.</summary>
    public static string? Notes =>
        Environment.GetEnvironmentVariable(NotesVariable) is { Length: > 0 } value ? value : null;

    /// <summary>
    /// Prints the entry, appends it to <paramref name="goldenPath"/> when
    /// <see cref="AppendRequested"/>, and then stops the run with
    /// <see cref="RecordingRunStoppedException"/>.
    /// </summary>
    /// <remarks>
    /// There is deliberately no path through this method that returns. A recording run has not compared
    /// today's score with the latest entry, so a caller that continued into a comparison would be
    /// comparing against an entry the run itself wrote; a caller that continued into an assertion could
    /// report a pass it never earned. Throwing is what makes "green means compared" true.
    /// </remarks>
    public static void Record(string goldenPath, object entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goldenPath);
        ArgumentNullException.ThrowIfNull(entry);

        var json = JsonSerializer.Serialize(entry, EntryJson);

        Console.WriteLine("recorded measurement:");
        Console.WriteLine(json);

        // The test platform does not promise to show console output, so a wrapper that has to show the
        // entry asks for it by path instead of scraping the log.
        if (Environment.GetEnvironmentVariable(OutputVariable) is { Length: > 0 } output)
        {
            var full = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Console.WriteLine($"entry written to {full}");
        }

        if (AppendRequested)
        {
            Append(goldenPath, json);
            Console.WriteLine($"appended to {goldenPath}");
        }
        else
        {
            Console.WriteLine(
                $"not appended: set {AppendVariable}=1 to add it to {goldenPath}, or copy the entry above.");
        }

        // The entry is written; the comparison was not made. This is thrown rather than returned so
        // that no caller can fall through into the comparisons below it and no test can report a pass
        // that the comparison did not earn.
        throw new RecordingRunStoppedException(
            $"recorded a measurement in {goldenPath} and did not compare it with the latest entry, "
            + $"because {RecordVariable} is set. A recording run is not a pass: unset {RecordVariable} "
            + "and run again to check the entry against the recorded measurement. "
            + (AppendRequested
                ? $"The entry was appended to {goldenPath} and is now its latest measurement."
                : $"Nothing was appended: set {AppendVariable}=1 to add the entry to {goldenPath}."));
    }

    /// <summary>
    /// Adds one entry to the file's <c>measurements</c> array, leaving every byte already there alone.
    /// </summary>
    /// <remarks>
    /// The history is append-only, so this is an insertion into the text rather than a re-serialisation
    /// of the document: rewriting the whole file would reformat entries nobody touched and make a
    /// one-entry diff unreadable. What it refuses is the interesting part — a different fingerprint
    /// version, or a date that would put the entry before one already recorded.
    /// </remarks>
    public static void Append(string goldenPath, string entryJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goldenPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryJson);

        var file = File.ReadAllText(goldenPath);
        var newline = file.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var document = JsonNode.Parse(file) as JsonObject
            ?? throw new InvalidOperationException($"{goldenPath} is not a JSON object.");

        var entry = JsonNode.Parse(entryJson) as JsonObject
            ?? throw new InvalidOperationException("the measurement to append is not a JSON object.");

        var fileVersion = document["corpusFingerprintVersion"]?.GetValue<int>();
        var entryVersion = entry["corpusFingerprintVersion"]?.GetValue<int>();

        if (fileVersion != entryVersion)
        {
            throw new InvalidOperationException(
                $"{goldenPath} declares corpus fingerprint version {Describe(fileVersion)} and the entry was "
                + $"measured under {Describe(entryVersion)}. "
                + (CorpusFingerprintAlgorithm.Problem(entryVersion)
                   ?? "The file's own version is what needs to move, in the commit that changes the algorithm.")
                + " Nothing was appended.");
        }

        if (CorpusFingerprintAlgorithm.Problem(entryVersion) is { } versionProblem)
        {
            throw new InvalidOperationException($"the entry {versionProblem} Nothing was appended.");
        }

        var measuredOn = entry["measuredOn"]?.GetValue<string>()
            ?? throw new InvalidOperationException("the entry records no measuredOn, so its place in the history is unknown.");

        var measurements = document["measurements"] as JsonArray
            ?? throw new InvalidOperationException($"{goldenPath} has no measurements array, so there is nothing to append to.");

        if (measurements.Count > 0)
        {
            var latest = measurements[^1]?["measuredOn"]?.GetValue<string>();

            if (latest is not null && string.CompareOrdinal(measuredOn, latest) < 0)
            {
                throw new InvalidOperationException(
                    $"the entry is dated {measuredOn} and the newest recorded measurement is {latest}: the list "
                    + "is append-only and ordered by date, so a back-dated run needs a note saying which entry "
                    + "it supersedes. Nothing was appended.");
            }
        }

        var close = MeasurementsArrayEnd(file, goldenPath);
        var last = close - 1;

        while (last >= 0 && char.IsWhiteSpace(file[last]))
        {
            last--;
        }

        var body = string.Join(
            newline,
            entryJson.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n')
                .Select(line => line.Length == 0 ? line : "    " + line));

        var separator = file[last] == '[' ? newline : "," + newline;

        var updated = file[..(last + 1)] + separator + body + file[(last + 1)..];

        File.WriteAllText(goldenPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static bool Flag(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value && value != "0";

    private static string Describe(int? version) => version?.ToString() ?? "(none)";

    /// <summary>Index of the bracket that closes the <c>measurements</c> array, ignoring brackets inside strings.</summary>
    private static int MeasurementsArrayEnd(string text, string path)
    {
        var key = text.IndexOf("\"measurements\"", StringComparison.Ordinal);

        if (key < 0)
        {
            throw new InvalidOperationException($"{path} has no measurements property to append to.");
        }

        var open = text.IndexOf('[', key);

        if (open < 0)
        {
            throw new InvalidOperationException($"{path} has a measurements property that is not an array.");
        }

        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var index = open; index < text.Length; index++)
        {
            var character = text[index];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    break;
                case '[':
                    depth++;
                    break;
                case ']':
                    depth--;

                    if (depth == 0)
                    {
                        return index;
                    }

                    break;
            }
        }

        throw new InvalidOperationException($"{path} has a measurements array that never closes.");
    }
}
