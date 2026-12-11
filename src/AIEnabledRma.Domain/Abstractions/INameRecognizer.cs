namespace AIEnabledRma.Domain.Abstractions;

/// <summary>
/// Finds personal names in text the redactor has already been through, to widen its recall past the
/// cues it can see on its own.
/// </summary>
/// <remarks>
/// The deterministic pass recognises a name only where a title or an introduction marks one, which
/// was measured on 2026-12-06 as 0 of 6 on names with no cue in front of them (`plan.md` §9, row 6).
/// An implementation of this interface is the optional other half: a model that reads the text and
/// proposes the spans it believes are people.
///
/// The texts an implementation receives have already been redacted, and that is the contract rather
/// than an accident of call order — a pass that widened what leaves the process would defeat the
/// reason it exists. An implementation proposes candidates only. Deciding what to mask, and under
/// which placeholder, stays with <see cref="IPiiRedactionSession"/>, the only thing that can keep one
/// person on one index for the length of a conversation.
/// </remarks>
public interface INameRecognizer
{
    /// <summary>Stable identifier for the active provider, for logs and diagnostics.</summary>
    string ProviderName { get; }

    /// <summary>
    /// The names the text appears to contain. Returning none is a normal answer; throwing means the
    /// pass could not run, and the caller records that and carries on with the deterministic half
    /// rather than failing the triage.
    /// </summary>
    Task<IReadOnlyList<string>> FindNamesAsync(
        IReadOnlyList<string> redactedTexts,
        CancellationToken cancellationToken);
}
