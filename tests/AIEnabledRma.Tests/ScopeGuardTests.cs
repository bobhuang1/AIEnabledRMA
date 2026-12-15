using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Triage;

namespace AIEnabledRma.Tests;

/// <summary>
/// The scope guard is the only thing between a question and the model, and every refusal is a
/// decision a customer sees. These tests pin that surface directly - the constructor's contract, the
/// reason written to the audit log for each refusal, the boundary of the topic ratio, and which turns
/// of a conversation count - because the tests that already existed exercised it through the pipeline
/// and the shipped corpus, where a reason and a boundary could change without an assertion naming
/// either.
/// </summary>
/// <remarks>
/// The vocabulary is spelled out here rather than read from the corpus: a test that asks whether
/// "power" is in scope should not change its answer when an article is edited.
/// </remarks>
public sealed class ScopeGuardTests
{
    private const string DefaultRefusal =
        "I can only help with troubleshooting the item you are returning. "
        + "If you need help with anything else, please contact our support team.";

    [Fact]
    public void A_null_option_or_vocabulary_is_refused_by_the_constructor()
    {
        // Both guards are the constructor's contract: without them the type is built and fails
        // later, where the parameter that was null is no longer in the stack trace.
        var options = Assert.Throws<ArgumentNullException>(() => new ScopeGuard(null!, [["power"]]));
        Assert.Equal("options", options.ParamName);

        var vocabulary = Assert.Throws<ArgumentNullException>(
            () => new ScopeGuard(new ScopeGuardOptions(), null!));
        Assert.Equal("topicVocabulary", vocabulary.ParamName);
    }

    [Fact]
    public void A_vocabulary_with_no_topic_word_is_refused_with_the_message_it_states()
    {
        // The message is the whole diagnosis an operator gets for a corpus that derives nothing, so
        // it is asserted rather than a substring of it.
        var empty = Assert.Throws<ArgumentException>(() => new ScopeGuard(new ScopeGuardOptions(), []));

        Assert.Equal(
            "The scope guard needs at least one topic word; with an empty vocabulary it "
            + "refuses every question as off-topic. (Parameter 'topicVocabulary')",
            empty.Message);

        // A vocabulary of nothing but function words refuses every question the same way, so it is
        // the same refusal rather than a guard that silently knows nothing.
        Assert.Throws<ArgumentException>(
            () => new ScopeGuard(new ScopeGuardOptions(), [["will", "not", "these"]]));
    }

    [Fact]
    public void A_null_request_is_refused_before_the_session_is_read()
    {
        var error = Assert.Throws<ArgumentNullException>(
            () => Guard("power").Evaluate(null!, [Article()]));

        // The guard's own refusal, not the NullReferenceException reading `Devices` raises.
        Assert.Equal("request", error.ParamName);
    }

    [Fact]
    public void A_session_with_no_device_is_out_of_scope_for_that_reason()
    {
        var result = Guard("power").Evaluate(Request(devices: []), [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("no-devices-in-session", result.Reason);

        // A refusal carries the configured message, both halves of the default one included.
        Assert.Equal(DefaultRefusal, result.RefusalMessage);
    }

    [Fact]
    public void A_request_with_no_text_is_out_of_scope_for_that_reason()
    {
        var result = Guard("power").Evaluate(Request(statement: "   "), [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("empty-input", result.Reason);
    }

    [Fact]
    public void A_session_with_no_article_for_its_devices_is_out_of_scope_for_that_reason()
    {
        // At least one article in the session's family is the strongest signal, and it is checked
        // before the words of the question are read.
        var result = Guard("power").Evaluate(Request(), []);

        Assert.False(result.InScope);
        Assert.Equal("no-scoped-knowledge", result.Reason);
    }

    [Fact]
    public void An_explicit_out_of_domain_phrase_is_refused_for_that_reason()
    {
        var options = new ScopeGuardOptions { DenyPhrases = ["lottery"] };
        var guard = new ScopeGuard(options, [["power"]]);

        var result = guard.Evaluate(Request(statement: "power lottery numbers"), [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("out-of-domain-phrase", result.Reason);
    }

    [Fact]
    public void A_question_of_only_function_words_is_out_of_scope_for_that_reason()
    {
        var result = Guard("power").Evaluate(Request(statement: "will not the these"), [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("no-meaningful-tokens", result.Reason);
    }

    [Fact]
    public void A_question_below_the_topic_ratio_is_out_of_scope_for_that_reason()
    {
        var result = Guard("power").Evaluate(Request(statement: "the weather is fine"), [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("off-topic", result.Reason);
        Assert.Equal(DefaultRefusal, result.RefusalMessage);
        Assert.False(result.OnTopic);
    }

    [Fact]
    public void A_topic_word_below_the_ratio_is_still_off_topic()
    {
        // One topic word among six is a ratio below the default 0.2 minimum. Dividing by the token
        // count refuses it; multiplying by the same count would count the one hit six times and
        // let the question through.
        var result = Guard("power").Evaluate(
            Request(statement: "power alpha bravo charlie delta echo"), [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("off-topic", result.Reason);
    }

    [Fact]
    public void A_zero_ratio_floor_keeps_a_function_word_question_on_topic()
    {
        // The ratio of a question with no meaningful tokens is zero, not a division by zero. With a
        // floor of zero that zero still clears it, and the question is refused for the missing
        // corpus rather than for being off topic.
        var options = new ScopeGuardOptions { MinimumTopicTokenRatio = 0d };
        var guard = new ScopeGuard(options, [["power"]]);

        var result = guard.Evaluate(Request(statement: "will not the these"), []);

        Assert.False(result.InScope);
        Assert.Equal("no-scoped-knowledge", result.Reason);
        Assert.True(result.OnTopic);
    }

    [Fact]
    public void An_on_topic_question_says_it_is_in_scope()
    {
        var result = Guard("power", "indicator").Evaluate(Request(), [Article()]);

        Assert.True(result.InScope);
        Assert.Equal("in-scope", result.Reason);
        Assert.True(result.OnTopic);

        // Nothing was refused, so nothing is quoted back to the customer.
        Assert.Null(result.RefusalMessage);
    }

    [Fact]
    public void A_ratio_exactly_at_the_minimum_is_still_in_scope()
    {
        // Five topic tokens with one hit is exactly the default 0.2 minimum. The comparison is `<`,
        // so a question at the boundary is answered; `<=` would refuse it and the customer would be
        // told an on-topic question is out of scope.
        var result = Guard("power").Evaluate(
            Request(statement: "power alpha beta gamma delta"), [Article()]);

        Assert.True(result.InScope);
        Assert.Equal("in-scope", result.Reason);
    }

    [Fact]
    public void A_customer_turn_is_part_of_the_question_when_the_statement_is_empty()
    {
        var result = Guard("power").Evaluate(
            Request(statement: "", conversation: [Customer("power supply is dead")]),
            [Article()]);

        Assert.True(result.InScope);
    }

    [Fact]
    public void Only_the_last_customer_turns_are_considered()
    {
        // Two customer turns, one on-topic and one not, and a limit of one. Taking the last turn
        // reads the question the customer has just asked; skipping it instead reads the old one and
        // answers a question that is no longer being asked.
        var options = new ScopeGuardOptions { CustomerTurnsToConsider = 1 };
        var guard = new ScopeGuard(options, [["power"]]);

        var result = guard.Evaluate(
            Request(
                statement: "",
                conversation: [Customer("power power"), Customer("weather weather")]),
            [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("off-topic", result.Reason);
    }

    [Fact]
    public void An_assistant_turn_is_not_part_of_the_question()
    {
        // Including the assistant's own words would let it talk itself into scope: the question here
        // is about the weather, and only the assistant mentions power.
        var result = Guard("power").Evaluate(
            Request(
                statement: "",
                conversation:
                [
                    Customer("weather"),
                    new TriageTurn { Role = TriageRole.Assistant, Content = "power power power" },
                ]),
            [Article()]);

        Assert.False(result.InScope);
        Assert.Equal("off-topic", result.Reason);
    }

    private static ScopeGuard Guard(params string[] vocabulary) =>
        new(new ScopeGuardOptions(), [vocabulary]);

    private static TriageRequest Request(
        string statement = "the indicator light is dark",
        IReadOnlyList<TriageTurn>? conversation = null,
        IReadOnlyList<TriageDeviceContext>? devices = null) => new()
    {
        Devices = devices ?? [Device()],
        Conversation = conversation ?? [],
        CustomerStatement = statement,
        CorrelationId = "test-correlation",
    };

    private static TriageTurn Customer(string content) =>
        new() { Role = TriageRole.Customer, Content = content };

    private static TriageDeviceContext Device() => new()
    {
        SerialNumber = "SN-1",
        ProductName = "Vertex Widget",
        Model = "VW-100",
        Sku = "VW-100-BLK",
        FirmwareVersion = "1.2.3",
        ProductCategory = "power",
        IsInWarranty = true,
        ScopeTokens = new HashSet<string>(["Vertex Widget"], StringComparer.OrdinalIgnoreCase),
    };

    private static RetrievedArticle Article() => new()
    {
        Id = "kb-0001",
        Title = "Unit will not power on",
        Category = "power",
        Score = 0.9,
        Snippet = "Check the indicator and the supply.",
    };
}
