using System.Text.Json;
using AIEnabledRma.Ai;
using AIEnabledRma.Domain.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIEnabledRma.Tests;

/// <summary>
/// The model half of the name pass: what it asks a provider, what an answer is allowed to be, and
/// what it refuses. Nothing else in the suite constructs this class — the pipeline tests hand the
/// seam a <c>StubNameRecognizer</c> — so the prompt, the one-completion rule and the parsing below
/// had no test in front of them at all.
/// </summary>
/// <remarks>
/// The class is the point where a hostile or broken provider meets the pipeline: the interface's
/// contract says returning nothing is normal and throwing means the pass could not run, and this is
/// the only implementation that turns prose into that contract. So the malformed answers are the
/// interesting half of the file, not the happy path.
/// </remarks>
public sealed class ModelNameRecognizerTests
{
    [Fact]
    public async Task One_completion_carries_the_statement_and_every_turn()
    {
        var model = Answering(Json());
        var names = await Recognizer(model)
            .FindNamesAsync(["the screen flickers", "it started on Tuesday"], CancellationToken.None);

        Assert.Empty(names);
        var request = Assert.Single(model.Requests);

        // One call for the statement and every turn: a name seen in one turn is the same person in
        // the next, and a call per turn would let the model number them apart.
        Assert.Equal(2, request.Messages.Count);
        Assert.Equal("system", request.Messages[0].Role);
        Assert.Contains("[EMAIL_1]", request.Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("JSON", request.Messages[0].Content, StringComparison.Ordinal);
        Assert.Equal("user", request.Messages[1].Role);
        Assert.Equal("the screen flickers\n---\nit started on Tuesday", request.Messages[1].Content);

        // Deterministic, bounded, and answered against the agreed shape: the same statement costs
        // the same call twice.
        Assert.Equal(0m, request.Temperature);
        Assert.Equal(200, request.MaxOutputTokens);
        Assert.Contains("\"names\"", request.ResponseSchemaJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Blank_texts_are_not_sent_and_no_completion_is_spent_on_nothing()
    {
        var model = Answering(Json("Ada"));

        var names = await Recognizer(model).FindNamesAsync(["", "   "], CancellationToken.None);

        Assert.Empty(names);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_null_list_is_refused_before_a_completion_is_spent()
    {
        var model = Answering(Json());

        var error = await Assert.ThrowsAsync<ArgumentNullException>(
            () => Recognizer(model).FindNamesAsync(null!, CancellationToken.None));

        // The guard's own refusal, not the one LINQ raises when the null reaches the first call:
        // both are ArgumentNullException, and the parameter they name is what tells them apart.
        Assert.Equal("redactedTexts", error.ParamName);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task Names_are_read_from_the_object_a_provider_wrapped_in_prose()
    {
        var model = Answering("Here you go:\n{\"names\":[\"Ada\",\"Grace\"]}\nAnything else?");

        var names = await Recognizer(model).FindNamesAsync(["text"], CancellationToken.None);

        Assert.Equal(["Ada", "Grace"], names);
    }

    [Theory]
    [InlineData("", "The name pass answered with nothing.")]
    [InlineData("   ", "The name pass answered with nothing.")]
    [InlineData("I could not find any names.", "The name pass did not answer with a JSON object.")]
    [InlineData("{", "The name pass did not answer with a JSON object.")]
    [InlineData("{}", "The name pass answered without a names array.")]
    [InlineData("{\"people\":[\"Ada\"]}", "The name pass answered without a names array.")]
    [InlineData("{\"names\":\"Ada\"}", "The name pass answered without a names array.")]
    public async Task An_answer_that_is_not_the_agreed_object_is_a_failure(string answer, string expected)
    {
        var model = Answering(answer);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Recognizer(model).FindNamesAsync(["text"], CancellationToken.None));

        // A failure rather than an empty list, so the pipeline records a broken provider instead of
        // reading "no names" into a text nobody examined. The message is asserted because the
        // pipeline logs the exception: "answered with nothing", "did not answer with a JSON object"
        // and "answered without a names array" are three different providers being broken, and a
        // change that collapsed them into one would take the diagnosis with it.
        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public async Task Only_trimmed_strings_no_longer_than_a_name_are_candidates()
    {
        var longest = new string('a', 64);
        var tooLong = new string('a', 65);
        var answer = JsonSerializer.Serialize(new
        {
            names = new object[] { "  Ada  ", "", "   ", 7, null!, longest, tooLong },
        });

        var names = await Recognizer(Answering(answer)).FindNamesAsync(["text"], CancellationToken.None);

        Assert.Equal(["Ada", longest], names);
    }

    [Fact]
    public async Task The_candidate_count_is_bounded()
    {
        var answer = JsonSerializer.Serialize(new
        {
            names = Enumerable.Range(1, 40).Select(index => "name" + index).ToArray(),
        });

        var names = await Recognizer(Answering(answer)).FindNamesAsync(["text"], CancellationToken.None);

        Assert.Equal(32, names.Count);
        Assert.Equal("name1", names[0]);
        Assert.Equal("name32", names[^1]);
    }

    [Fact]
    public async Task A_provider_failure_is_not_turned_into_an_empty_answer()
    {
        var model = new StubChatModel(new InvalidOperationException("the provider is down"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Recognizer(model).FindNamesAsync(["text"], CancellationToken.None));
    }

    [Fact]
    public async Task The_log_line_carries_the_count_and_no_person()
    {
        var logger = new CapturingLogger();

        await Recognizer(Answering(Json("Ada", "Grace")), logger)
            .FindNamesAsync(["text"], CancellationToken.None);

        var written = Assert.Single(logger.Messages);
        Assert.Contains("2", written, StringComparison.Ordinal);
        Assert.DoesNotContain("Ada", written, StringComparison.Ordinal);
        Assert.DoesNotContain("Grace", written, StringComparison.Ordinal);
    }

    [Fact]
    public void The_provider_name_says_which_half_of_the_pass_answered()
    {
        Assert.Equal("stub:name-pass", Recognizer(Answering(Json())).ProviderName);
    }

    private static StubChatModel Answering(string text) => new(new ChatCompletion { Text = text });

    private static ModelNameRecognizer Recognizer(
        IChatModel model, ILogger<ModelNameRecognizer>? logger = null) =>
        new(model, logger ?? NullLogger<ModelNameRecognizer>.Instance);

    private static string Json(params string[] names) => JsonSerializer.Serialize(new { names });

    private sealed class CapturingLogger : ILogger<ModelNameRecognizer>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
