using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace AIEnabledRma.Domain.Observability;

/// <summary>
/// Keeps every measurement of <see cref="RmaMetrics"/> and writes them in the Prometheus text
/// format, so an operator or a monitor can read the counters and the model-wait histogram over
/// HTTP instead of searching the log for the sentence that described them.
/// </summary>
/// <remarks>
/// Written against <see cref="MeterListener"/> rather than an exporter package: the instruments are
/// a small fixed set, the format is one page of the Prometheus exposition spec, and a scraping
/// endpoint is not worth a new dependency in a project that ships no telemetry stack yet. A
/// deployment that grows a real collector replaces this listener with the OpenTelemetry exporter and
/// keeps the instruments, because the instruments are the part that names what is being counted.
///
/// Counters are reported with <c>_total</c> and <c>type counter</c>. Histograms are reported with
/// <c>_bucket</c>, <c>_sum</c> and <c>_count</c> and <c>type histogram</c>, using the bucket
/// boundaries the instrument declares. A listener that only subscribed to <c>long</c> measurements
/// would omit every histogram, which is the instrument the slow-model alert reads.
/// </remarks>
public sealed class MetricsSnapshot : IDisposable
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Entry> _gauges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HistogramEntry> _histograms = new(StringComparer.Ordinal);
    private readonly MeterListener _listener;

    public MetricsSnapshot()
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == RmaMetrics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };

        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var labels = Labels(tags);

            if (instrument is Gauge<long>)
            {
                var gauge = _gauges.GetOrAdd(
                    $"{instrument.Name}|{labels}",
                    _ => new Entry(instrument.Name, labels, instrument.Description, instrument.Unit));
                gauge.Set(value);
                return;
            }

            var entry = _entries.GetOrAdd(
                $"{instrument.Name}|{labels}",
                _ => new Entry(instrument.Name, labels, instrument.Description, instrument.Unit));

            entry.Add(value);
        });

        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (instrument is not Histogram<double>)
            {
                return;
            }

            var labels = Labels(tags);
            var entry = _histograms.GetOrAdd(
                $"{instrument.Name}|{labels}",
                _ => new HistogramEntry(
                    instrument.Name,
                    labels,
                    instrument.Description,
                    instrument.Unit,
                    RmaMetrics.BucketBoundariesFor(instrument.Name)));

            entry.Observe(value);
        });

        _listener.Start();

        // After the listener is listening, so the zeros go through the same path as every later
        // measurement: a deployment whose first scrape comes before its first triage answers
        // with zeros rather than an empty body, which a dashboard cannot tell from "no data".
        RmaMetrics.Seed();
    }

    /// <summary>The current totals as one Prometheus text document.</summary>
    public string Render()
    {
        var text = new StringBuilder();

        foreach (var instrument in _entries.Values
                     .GroupBy(entry => entry.Name, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var name = PrometheusName(instrument.Key);
            var description = instrument.First().Description;

            text.Append("# HELP ").Append(name).Append(' ')
                .Append(EscapeHelp(string.IsNullOrWhiteSpace(description) ? name : description))
                .Append('\n');
            text.Append("# TYPE ").Append(name).Append(" counter\n");

            foreach (var entry in instrument.OrderBy(e => e.Labels, StringComparer.Ordinal))
            {
                text.Append(name);

                if (entry.Labels.Length > 0)
                {
                    text.Append('{').Append(entry.Labels).Append('}');
                }

                text.Append(' ').Append(entry.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        foreach (var instrument in _gauges.Values
                     .GroupBy(entry => entry.Name, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var name = BaseName(instrument.Key);
            var description = instrument.First().Description;

            text.Append("# HELP ").Append(name).Append(' ')
                .Append(EscapeHelp(string.IsNullOrWhiteSpace(description) ? name : description))
                .Append('\n');
            text.Append("# TYPE ").Append(name).Append(" gauge\n");

            foreach (var entry in instrument.OrderBy(e => e.Labels, StringComparer.Ordinal))
            {
                text.Append(name);
                AppendLabels(text, entry.Labels);
                text.Append(' ').Append(entry.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        foreach (var instrument in _histograms.Values
                     .GroupBy(entry => entry.Name, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var first = instrument.First();
            var name = PrometheusHistogramName(first.Name, first.Unit);
            var description = first.Description;

            text.Append("# HELP ").Append(name).Append(' ')
                .Append(EscapeHelp(string.IsNullOrWhiteSpace(description) ? name : description))
                .Append('\n');
            text.Append("# TYPE ").Append(name).Append(" histogram\n");

            foreach (var entry in instrument.OrderBy(e => e.Labels, StringComparer.Ordinal))
            {
                var sample = entry.Snapshot();

                for (var i = 0; i < sample.Buckets.Length; i++)
                {
                    var boundary = i < entry.Boundaries.Length
                        ? FormatBoundary(entry.Boundaries[i])
                        : "+Inf";

                    text.Append(name).Append("_bucket{")
                        .Append(WithExtraLabel(entry.Labels, "le", boundary))
                        .Append("} ").Append(sample.Buckets[i].ToString(CultureInfo.InvariantCulture))
                        .Append('\n');
                }

                text.Append(name).Append("_sum");
                AppendLabels(text, entry.Labels);
                text.Append(' ').Append(sample.Sum.ToString("G17", CultureInfo.InvariantCulture)).Append('\n');

                text.Append(name).Append("_count");
                AppendLabels(text, entry.Labels);
                text.Append(' ').Append(sample.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        return text.ToString();
    }

    public void Dispose() => _listener.Dispose();

    /// <summary>
    /// <c>rma.triage.outcomes</c> is the instrument's name; a counter's series ends in
    /// <c>_total</c>, and a dot is not a character a metric name may carry.
    /// </summary>
    private static string PrometheusName(string instrument) => BaseName(instrument) + "_total";

    /// <summary>The instrument name in the metric-name alphabet, without a suffix.</summary>
    private static string BaseName(string instrument) =>
        instrument.Replace('.', '_').Replace('-', '_');

    /// <summary>
    /// A histogram's Prometheus name carries its unit, so seconds become <c>_seconds</c>. The alert
    /// rule reads that full name, not the bare instrument name.
    /// </summary>
    private static string PrometheusHistogramName(string instrument, string? unit)
    {
        var name = BaseName(instrument);

        if (string.Equals(unit, "s", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith("_seconds", StringComparison.Ordinal))
        {
            name += "_seconds";
        }

        return name;
    }

    private static string FormatBoundary(double value) =>
        value.ToString("G", CultureInfo.InvariantCulture);

    private static void AppendLabels(StringBuilder text, string labels)
    {
        if (labels.Length > 0)
        {
            text.Append('{').Append(labels).Append('}');
        }
    }

    private static string WithExtraLabel(string labels, string key, string value)
    {
        var extra = $"{key}=\"{EscapeLabel(value)}\"";

        return labels.Length == 0 ? extra : $"{labels},{extra}";
    }

    /// <summary>The tags as <c>a="x",b="y"</c>, sorted so one series cannot appear twice by order.</summary>
    private static string Labels(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var pairs = new List<KeyValuePair<string, string>>(tags.Length);

        foreach (var tag in tags)
        {
            pairs.Add(new KeyValuePair<string, string>(
                tag.Key,
                Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty));
        }

        pairs.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));

        return string.Join(",", pairs.Select(pair => $"{pair.Key}=\"{EscapeLabel(pair.Value)}\""));
    }

    private static string EscapeLabel(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string EscapeHelp(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private sealed class Entry(string name, string labels, string? description, string? unit)
    {
        private long _value;

        public string Name { get; } = name;

        public string Labels { get; } = labels;

        public string? Description { get; } = description;

        public string? Unit { get; } = unit;

        public long Value => Interlocked.Read(ref _value);

        public void Add(long value) => Interlocked.Add(ref _value, value);

        public void Set(long value) => Interlocked.Exchange(ref _value, value);
    }

    private sealed class HistogramEntry
    {
        private readonly Lock _gate = new();
        private readonly long[] _buckets;
        private long _count;
        private double _sum;

        public HistogramEntry(
            string name,
            string labels,
            string? description,
            string? unit,
            IReadOnlyList<double> boundaries)
        {
            Name = name;
            Labels = labels;
            Description = description;
            Unit = unit;
            Boundaries = [.. boundaries];
            _buckets = new long[Boundaries.Length + 1];
        }

        public string Name { get; }

        public string Labels { get; }

        public string? Description { get; }

        public string? Unit { get; }

        public double[] Boundaries { get; }

        public void Observe(double value)
        {
            lock (_gate)
            {
                var index = Array.FindIndex(Boundaries, boundary => value <= boundary);
                if (index < 0)
                {
                    index = Boundaries.Length;
                }

                for (var i = index; i < _buckets.Length; i++)
                {
                    _buckets[i]++;
                }

                _count++;
                _sum += value;
            }
        }

        public HistogramSample Snapshot()
        {
            lock (_gate)
            {
                return new HistogramSample([.. _buckets], _count, _sum);
            }
        }
    }

    private sealed record HistogramSample(long[] Buckets, long Count, double Sum);
}
