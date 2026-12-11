namespace AIEnabledRma.Rag.Evaluation;

/// <summary>
/// Ends a recording run. The run wrote its entry and did not compare it with the latest one, so it is not
/// a pass, and this exception is how that is said instead of a green result.
/// </summary>
/// <remarks>
/// <see cref="GoldenSetRecording.Record"/> throws this instead of returning, so a golden-set acceptance
/// test cannot fall through into its comparisons after recording: a green run of that test has to mean
/// the comparison ran. The recording script expects this type, because a recording run that came back
/// green would be a run whose comparison never happened.
/// </remarks>
public sealed class RecordingRunStoppedException(string message) : InvalidOperationException(message);
