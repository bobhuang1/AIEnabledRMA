using System.Text.Json;
using System.Text.RegularExpressions;
using AIEnabledRma.Domain.Abstractions;
using AIEnabledRma.Domain.Triage;

namespace AIEnabledRma.Tests;

/// <summary>
/// The hosted-provider eval switch is exercised against a local OpenAI-compatible endpoint, with
/// no network and no real key. The test goes through the same environment variable names
/// scripts/record-measurement.sh passes, so a renamed variable or a broken provider path fails here.
/// </summary>
public sealed class HostedProviderEvalTests
{
    [Fact]
    public async Task The_eval_pipeline_uses_the_hosted_provider_environment_against_a_local_stub()
    {
        string? body = null;
        string? authorization = null;

        await using var stub = new TestHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/chat/completions")
            {
                body = request.Body;
                authorization = request.Header("Authorization");

                var articleId = "kb-0007";
                using (var document = JsonDocument.Parse(request.Body))
                {
                    foreach (var message in document.RootElement.GetProperty("messages").EnumerateArray())
                    {
                        var content = message.GetProperty("content").GetString() ?? string.Empty;
                        var match = Regex.Match(content, "<article\\s+id=\"([^\"]+)\"");
                        if (match.Success)
                        {
                            articleId = match.Groups[1].Value;
                            break;
                        }
                    }
                }

                var verdict = JsonSerializer.Serialize(new
                {
                    resolved = false,
                    confidence = 0.6,
                    summary = "The local hosted eval stub answered.",
                    problem_category_code = "power",
                    steps = new[]
                    {
                        new { instruction = "Try the stub step.", article_id = articleId },
                    },
                    article_ids = new[] { articleId },
                    out_of_scope = false,
                });

                var completion = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["id"] = "chatcmpl-local",
                    ["object"] = "chat.completion",
                    ["created"] = 0,
                    ["model"] = "local-eval-model",
                    ["choices"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["index"] = 0,
                            ["message"] = new Dictionary<string, object?>
                            {
                                ["role"] = "assistant",
                                ["content"] = verdict,
                            },
                            ["finish_reason"] = "stop",
                        },
                    },
                    ["usage"] = new Dictionary<string, object?>
                    {
                        ["prompt_tokens"] = 10,
                        ["completion_tokens"] = 5,
                        ["total_tokens"] = 15,
                    },
                });

                return TestHttpResponse.Json(completion);
            }

            return TestHttpResponse.Json("""{"error":"unexpected request"}""", 404);
        });

        var environment = new Dictionary<string, string?>
        {
            ["RMA_EVAL_AI_PROVIDER"] = "openai-compatible",
            ["RMA_EVAL_AI_BASE_URL"] = stub.Url + "/v1",
            ["RMA_EVAL_AI_MODEL"] = "local-eval-model",
            ["RMA_EVAL_AI_API_KEY"] = "local-eval-key",
        };

        await using var eval = TriageGoldenSetTests.EvalPipeline.Build(
            Path.Combine(RepositoryRoot(), "knowledge-base"),
            ["Vertex Widget", "Nimbus Beacon"],
            [],
            environment);

        Assert.Empty(eval.Loaded.Errors);

        var result = await eval.Pipeline.TriageAsync(
            new TriageRequest
            {
                Devices =
                [
                    new TriageDeviceContext
                    {
                        SerialNumber = "EVAL-0001",
                        ProductName = "Vertex Widget",
                        Model = "EVAL",
                        Sku = "EVAL-SKU",
                        IsInWarranty = true,
                        ScopeTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Vertex Widget" },
                    },
                ],
                Conversation = [],
                CustomerStatement = "I spilled water on it and now it will not power on.",
                CorrelationId = "hosted-eval-stub",
            },
            TestContext.Current.CancellationToken);

        Assert.False(result.UsedFallback);
        Assert.Equal("The local hosted eval stub answered.", result.Verdict.Summary);
        Assert.NotEmpty(result.Verdict.ArticleIds);

        var request = Assert.Single(stub.Requests);
        Assert.Equal("/v1/chat/completions", request.Path);
        Assert.Equal("Bearer local-eval-key", authorization);

        using var parsed = JsonDocument.Parse(body!);
        Assert.Equal("local-eval-model", parsed.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public void The_recording_script_passes_the_hosted_provider_variables_by_name_only()
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "scripts", "record-measurement.sh"));

        Assert.Contains("RMA_EVAL_AI_PROVIDER=$provider_value", script, StringComparison.Ordinal);
        Assert.Contains("RMA_EVAL_AI_BASE_URL=$base_url", script, StringComparison.Ordinal);
        Assert.Contains("RMA_EVAL_AI_MODEL=$model", script, StringComparison.Ordinal);
        Assert.Contains("env_args+=(-e RMA_EVAL_AI_API_KEY)", script, StringComparison.Ordinal);

        // The key's value must never be placed in docker's argv. That form is the one that leaks it
        // to `ps` and to the shell history.
        Assert.DoesNotContain("RMA_EVAL_AI_API_KEY=$", script, StringComparison.Ordinal);
        Assert.DoesNotContain("RMA_EVAL_AI_API_KEY=${", script, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException($"AIEnabledRma.slnx was not found above {AppContext.BaseDirectory}.");
    }
}
