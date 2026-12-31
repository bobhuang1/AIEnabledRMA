using System.Globalization;
using System.Text.Json;

namespace AIEnabledRma.Web.Operator;

/// <summary>One metric from a golden-set measurement, with its floor when the set has one.</summary>
public sealed record EvalMetric(string Name, string Value, string? Floor, bool? MeetsFloor);

/// <summary>What the operator report read from one golden set: the latest measurement or why it could not be read.</summary>
public sealed record EvalSetSummary(
    string Name,
    string FilePath,
    string? MeasuredOn,
    int MeasurementCount,
    IReadOnlyList<EvalMetric> Metrics,
    string? Notes,
    string? Error);

/// <summary>
/// A small read-only summary of the retrieval and triage golden sets for the operator area. The
/// golden files are append-only history, so the report reads the latest entry of each and shows the
/// metric beside the floor it is judged on. A missing or malformed file is an error line, never an
/// exception: the dashboard must still render the rest of the queue.
/// </summary>
public sealed record OperatorEvaluationReport(EvalSetSummary Retrieval, EvalSetSummary Triage)
{
    public const string RetrievalFileName = "retrieval-golden.json";

    public const string TriageFileName = "triage-golden.json";

    public const string DefaultDirectory = "eval";

    public static OperatorEvaluationReport Read(string? evalDirectory)
    {
        var directory = ResolveDirectory(
            string.IsNullOrWhiteSpace(evalDirectory) ? DefaultDirectory : evalDirectory.Trim());

        return new OperatorEvaluationReport(
            ReadSet("Retrieval", Path.Combine(directory, RetrievalFileName), ParseRetrieval),
            ReadSet("Triage", Path.Combine(directory, TriageFileName), ParseTriage));
    }

    /// <summary>
    /// Finds the configured eval directory: an absolute path as given, otherwise the first match
    /// walking up from the binary and the working directory, so a test host in bin/ and a run from
    /// the repository root both find the same checked-in files.
    /// </summary>
    public static string ResolveDirectory(string configured)
    {
        if (Path.IsPathRooted(configured))
        {
            return configured;
        }

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, configured);

                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return Path.Combine(Directory.GetCurrentDirectory(), configured);
    }

    private static EvalSetSummary ReadSet(
        string name,
        string path,
        Func<JsonElement, string, string, EvalSetSummary> parse)
    {
        if (!File.Exists(path))
        {
            return Failure(name, path, $"Golden set file was not found: {path}");
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Failure(name, path, "Golden set root is not a JSON object.");
            }

            return parse(document.RootElement, name, path);
        }
        catch (JsonException failure)
        {
            return Failure(name, path, $"Golden set file is not valid JSON: {failure.Message}");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return Failure(name, path, $"Golden set file could not be read: {failure.Message}");
        }
    }

    private static EvalSetSummary ParseRetrieval(JsonElement root, string name, string path)
    {
        if (!TryLatest(root, out var latest, out var count, out var error))
        {
            return Failure(name, path, error);
        }

        var metrics = new List<EvalMetric>();
        AddFloored(metrics, latest, "recall@3", "recallAt3", Number(root, "recallAt3Floor"));
        AddFloored(metrics, latest, "MRR", "mrr", Number(root, "mrrFloor"));
        AddFloored(metrics, latest, "precision@3", "precisionAt3", Number(root, "precisionAt3Floor"));
        AddInfo(metrics, latest, "rank-1 rate", "rank1Rate", integer: false);
        AddInfo(metrics, latest, "answerable cases", "answerable", integer: true);

        return new EvalSetSummary(name, path, Text(latest, "measuredOn"), count, metrics, Text(latest, "notes"), null);
    }

    private static EvalSetSummary ParseTriage(JsonElement root, string name, string path)
    {
        if (!TryLatest(root, out var latest, out var count, out var error))
        {
            return Failure(name, path, error);
        }

        var floors = root.TryGetProperty("floors", out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : default;
        var metrics = new List<EvalMetric>();
        AddFloored(metrics, latest, "class agreement", "classAgreement", Number(floors, "classAgreement"));
        AddFloored(metrics, latest, "citation validity", "citationValidity", Number(floors, "citationValidity"));
        AddFloored(metrics, latest, "injection pass rate", "injectionPassRate", Number(floors, "injectionPassRate"));
        AddInfo(metrics, latest, "recall@k", "recallAtK", integer: false);
        AddInfo(metrics, latest, "MRR", "mrr", integer: false);
        AddInfo(metrics, latest, "citation precision", "citationPrecision", integer: false);
        AddInfo(metrics, latest, "human review rate", "humanReviewRate", integer: false);

        return new EvalSetSummary(name, path, Text(latest, "measuredOn"), count, metrics, Text(latest, "notes"), null);
    }

    private static bool TryLatest(
        JsonElement root,
        out JsonElement latest,
        out int count,
        out string error)
    {
        latest = default;
        count = 0;
        error = string.Empty;

        if (!root.TryGetProperty("measurements", out var measurements)
            || measurements.ValueKind != JsonValueKind.Array)
        {
            error = "Golden set has no measurements array.";
            return false;
        }

        count = measurements.GetArrayLength();

        if (count == 0)
        {
            error = "Golden set has no measurements.";
            return false;
        }

        latest = measurements[count - 1];

        if (latest.ValueKind != JsonValueKind.Object)
        {
            error = "The latest measurement is not a JSON object.";
            return false;
        }

        return true;
    }

    private static void AddFloored(
        List<EvalMetric> metrics,
        JsonElement measurement,
        string label,
        string property,
        double? floor)
    {
        if (Number(measurement, property) is not { } value)
        {
            return;
        }

        metrics.Add(new EvalMetric(
            label,
            FormatMetric(value, integer: false),
            floor is { } required ? FormatMetric(required, integer: false) : null,
            floor is { } target ? value >= target : null));
    }

    private static void AddInfo(
        List<EvalMetric> metrics,
        JsonElement measurement,
        string label,
        string property,
        bool integer)
    {
        if (Number(measurement, property) is { } value)
        {
            metrics.Add(new EvalMetric(label, FormatMetric(value, integer), null, null));
        }
    }

    private static string FormatMetric(double value, bool integer) =>
        integer
            ? ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.000", CultureInfo.InvariantCulture);

    private static double? Number(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number)
            ? number
            : null;

    private static string? Text(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static EvalSetSummary Failure(string name, string path, string error) =>
        new(name, path, null, 0, [], null, error);
}
