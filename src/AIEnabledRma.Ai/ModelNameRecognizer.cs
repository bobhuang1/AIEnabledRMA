using System.Text.Json;
using AIEnabledRma.Domain.Abstractions;
using Microsoft.Extensions.Logging;

namespace AIEnabledRma.Ai;

/// <summary>
/// The optional model half of the P3 name pass: asks the configured chat model which spans of an
/// already-redacted text are personal names.
/// </summary>
/// <remarks>
/// It is one extra completion per triage, over text the redactor has already been through, and it
/// proposes candidates only — the session decides what to mask and under which placeholder.
///
/// The prompt states the exclusions the deterministic pass learned the hard way: placeholders are
/// the redactor's own output, and products, brands, streets, weekdays and months are capitalised
/// words that are not people. A model that answers outside that shape throws rather than guessing,
/// and the pipeline records the failure and carries on.
/// </remarks>
public sealed class ModelNameRecognizer(IChatModel model, ILogger<ModelNameRecognizer> logger) : INameRecognizer
{
    /// <summary>How many candidates one answer may contribute, bounded like every other model output.</summary>
    private const int MaxNames = 32;

    /// <summary>The longest string treated as a name. A sentence is not one.</summary>
    private const int MaxNameLength = 64;

    private const string SystemPrompt = """
        You find personal names in text a customer wrote about a faulty product.
        Reply with one JSON object and nothing else: {"names": ["..."]}

        List every personal name, in any script: first names, surnames, full names, and names a
        company wrote on a customer's behalf. Do not list:
        - placeholders in square brackets, such as [EMAIL_1], [PHONE_2] or [NAME_3];
        - company, brand, platform or product names;
        - street names, cities or countries;
        - weekdays, months or dates.
        If the text holds no personal name, reply {"names": []}.
        """;

    private const string ResponseSchema = """
        {
          "type": "object",
          "properties": {
            "names": { "type": "array", "items": { "type": "string" } }
          },
          "required": ["names"],
          "additionalProperties": false
        }
        """;

    public string ProviderName => model.ProviderName + ":name-pass";

    public async Task<IReadOnlyList<string>> FindNamesAsync(
        IReadOnlyList<string> redactedTexts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redactedTexts);

        var texts = redactedTexts.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        if (texts.Count == 0)
        {
            return [];
        }

        var completion = await model.CompleteAsync(
            new ChatRequest
            {
                Messages =
                [
                    new ChatMessage { Role = "system", Content = SystemPrompt },
                    // One call for the statement and every turn: a name seen in one turn is the same
                    // person in the next, and a call per turn would let the model number them apart.
                    new ChatMessage { Role = "user", Content = string.Join("\n---\n", texts) },
                ],
                Temperature = 0m,
                MaxOutputTokens = 200,
                ResponseSchemaJson = ResponseSchema,
            },
            cancellationToken);

        var names = Parse(completion.Text);

        // The count only: a log line naming the people a customer mentioned is the leak.
        logger.LogDebug("The name pass proposed {Count} candidate(s).", names.Count);

        return names;
    }

    /// <summary>
    /// Reads the answer. Anything that is not the agreed object is a failure rather than an empty
    /// list, so a provider that answered in prose is recorded as broken rather than as a text with
    /// no names in it.
    /// </summary>
    private static IReadOnlyList<string> Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("The name pass answered with nothing.");
        }

        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            throw new InvalidOperationException("The name pass did not answer with a JSON object.");
        }

        using var document = JsonDocument.Parse(text[start..(end + 1)]);

        if (!document.RootElement.TryGetProperty("names", out var names)
            || names.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("The name pass answered without a names array.");
        }

        var parsed = new List<string>();
        foreach (var entry in names.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var value = entry.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(value) && value!.Length <= MaxNameLength)
            {
                parsed.Add(value);
            }

            if (parsed.Count == MaxNames)
            {
                break;
            }
        }

        return parsed;
    }
}
