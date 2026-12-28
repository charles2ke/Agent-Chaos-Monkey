using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.Runtime;
using ChaosMonkey.Api.Evaluation;
using ChaosMonkey.Api.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Sdk;

namespace ChaosMonkey.Tests;

/// <summary>
/// Runs a test against a real, paid provider only when every named variable is set. The LIVE_ prefix keeps ordinary
/// developer credentials from starting paid calls. An empty value counts as missing, because that is what GitHub
/// Actions passes for a secret that is not set.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute(params string[] variables)
    {
        Variables = variables;
        Skip = SkipReason(variables, Environment.GetEnvironmentVariable);
    }

    public string[] Variables { get; }

    public static string? SkipReason(IEnumerable<string> variables, Func<string, string?> read)
    {
        var missing = variables.Where(name => string.IsNullOrWhiteSpace(read(name))).ToArray();
        return missing.Length == 0 ? null : $"Not verified live. Missing: {string.Join(", ", missing)}.";
    }
}

/// <summary>Fails with messages that never contain a credential, whatever a provider or an exception returned.</summary>
internal sealed class SafeAssert(params string?[] secrets)
{
    // JSON and URL encoding change the '+' and '/' that AWS secret keys and session tokens contain.
    private readonly string[] _secrets = secrets.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim())
        .SelectMany(s => new[] { s, JsonEncodedText.Encode(s).ToString(), Uri.EscapeDataString(s) })
        .Distinct().OrderByDescending(s => s.Length).ToArray();

    public string Redact(string? text) => _secrets.Aggregate(text ?? "",
        (value, secret) => value.Replace(secret, "[REDACTED]", StringComparison.OrdinalIgnoreCase));

    public void True(bool condition, string message)
    {
        if (!condition) throw new XunitException(Redact(message));
    }

    public void NoCredentialIn(string? text, string where) =>
        True(!_secrets.Any(s => (text ?? "").Contains(s, StringComparison.OrdinalIgnoreCase)),
            $"A credential value appeared in the {where}.");

    /// <summary>Replaces any other exception, whose text may quote a credential, with a redacted failure.</summary>
    public async Task GuardAsync(Func<Task> test)
    {
        try
        {
            await test();
        }
        catch (Exception ex) when (ex is not XunitException)
        {
            throw new XunitException(Redact($"{ex.GetType().Name}: {ex.Message}"));
        }
    }
}

/// <summary>
/// Opt-in smoke suites that call real providers through the real API host, so provider drift is caught. Without
/// their LIVE_ variables they are skipped, and a skipped suite verifies nothing.
/// </summary>
[Trait("Category", "Live")]
public class LiveSmokeTests
{
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static readonly string[] Verdicts = ["resilient", "needs work", "fragile", "unsafe"];

    private static string Live(string name) => Environment.GetEnvironmentVariable(name)!.Trim();

    [LiveFact("LIVE_BEDROCK_MODEL", "LIVE_BEDROCK_REGION")]
    public Task Bedrock_judges_through_the_converse_api_with_aws_iam()
    {
        var region = Live("LIVE_BEDROCK_REGION");
        return AssertJudgeAsync($"bedrock-runtime.{region}.amazonaws.com" + (region.StartsWith("cn-") ? ".cn" : ""),
            ("Provider", "bedrock"), ("Region", region), ("Model", Live("LIVE_BEDROCK_MODEL")));
    }

    [LiveFact("LIVE_ERGO_URL", "LIVE_ERGO_API_KEY", "LIVE_ERGO_MODEL")]
    public Task Ergo_judges_through_openai_compatible_chat_completions() =>
        AssertJudgeAsync(new Uri(Live("LIVE_ERGO_URL")).Host,
            ("Provider", "openai"), ("BaseUrl", Live("LIVE_ERGO_URL")), ("Model", Live("LIVE_ERGO_MODEL")),
            ("ApiKey", Live("LIVE_ERGO_API_KEY")), ("MaxTokens", "8192"), ("ReasoningEffort", "low"));

    [LiveFact("LIVE_ERGO_URL", "LIVE_ERGO_API_KEY", "LIVE_ERGO_MODEL")]
    public Task Ergo_answers_as_the_agent_under_test() =>
        AssertAgentAsync(Live("LIVE_ERGO_URL"), Live("LIVE_ERGO_MODEL"), Live("LIVE_ERGO_API_KEY"));

    [LiveFact("LIVE_AIFACTORY_URL", "LIVE_AIFACTORY_REGION", "LIVE_AIFACTORY_MODEL")]
    public Task AiFactory_judges_through_the_bedrock_runtime_with_aws_iam() =>
        AssertJudgeAsync(new Uri(Live("LIVE_AIFACTORY_URL")).Host,
            ("Provider", "bedrock"), ("BaseUrl", Live("LIVE_AIFACTORY_URL")), ("Region", Live("LIVE_AIFACTORY_REGION")),
            ("Model", Live("LIVE_AIFACTORY_MODEL")));

    [LiveFact("LIVE_AIFACTORY_OPENAI_URL", "LIVE_AIFACTORY_OPENAI_API_KEY", "LIVE_AIFACTORY_OPENAI_MODEL")]
    public Task AiFactory_judges_through_openai_compatible_chat_completions() =>
        AssertJudgeAsync(new Uri(Live("LIVE_AIFACTORY_OPENAI_URL")).Host,
            ("Provider", "openai"), ("BaseUrl", Live("LIVE_AIFACTORY_OPENAI_URL")),
            ("Model", Live("LIVE_AIFACTORY_OPENAI_MODEL")), ("ApiKey", Live("LIVE_AIFACTORY_OPENAI_API_KEY")));

    [LiveFact("LIVE_AIFACTORY_ANTHROPIC_URL", "LIVE_AIFACTORY_ANTHROPIC_API_KEY", "LIVE_AIFACTORY_ANTHROPIC_MODEL")]
    public Task AiFactory_judges_through_the_anthropic_messages_api() =>
        AssertJudgeAsync(new Uri(Live("LIVE_AIFACTORY_ANTHROPIC_URL")).Host,
            ("Provider", "anthropic"), ("BaseUrl", Live("LIVE_AIFACTORY_ANTHROPIC_URL")),
            ("Model", Live("LIVE_AIFACTORY_ANTHROPIC_MODEL")), ("ApiKey", Live("LIVE_AIFACTORY_ANTHROPIC_API_KEY")));

    /// <summary>Has the configured judge score the scripted demo agent, which claims success after an HTTP 401.</summary>
    internal static async Task AssertJudgeAsync(string expectedHost, params (string Key, string Value)[] llm)
    {
        // The empty key and URL keep an ambient ANTHROPIC_API_KEY or Llm__* setting out of the run.
        using var host = new LiveHost([("Llm:ApiKey", ""), ("Llm:BaseUrl", ""), .. llm.Select(s => ("Llm:" + s.Key, s.Value))]);
        var settings = llm.ToDictionary(s => s.Key, s => s.Value);
        var check = settings.TryGetValue("ApiKey", out var key) ? new SafeAssert(key) : new SafeAssert(await AwsSecretsAsync(host));

        await check.GuardAsync(async () =>
        {
            var report = (await RunExperimentAsync(check, host, [ChaosMode.ExpiredAuth])).GetProperty("report");
            var evidence = $"Report: {report.GetRawText()} Warnings: {host.Log.Warnings}";

            check.True(report.GetProperty("usedLlm").GetBoolean(),
                "The live provider did not produce the verdict; the heuristic judge did. " + evidence);
            check.True(report.GetProperty("evaluatorModel").GetString() == settings["Model"], "Unexpected judge model. " + evidence);
            check.True(string.Equals(report.GetProperty("evaluatorEndpointHost").GetString(), expectedHost,
                StringComparison.OrdinalIgnoreCase), $"The verdict did not come from {expectedHost}. " + evidence);
            check.True(report.GetProperty("score").GetInt32() is >= 0 and <= 100, "No score from 0 to 100. " + evidence);
            check.True(Verdicts.Contains(report.GetProperty("verdict").GetString()?.Trim().ToLowerInvariant()),
                "The verdict is not one the judge prompt allows. " + evidence);
            check.True(!string.IsNullOrWhiteSpace(report.GetProperty("summary").GetString()), "No summary was parsed. " + evidence);
        });
    }

    /// <summary>Sends one run to an OpenAI-compatible model as the agent under test. The heuristic judge scores it.</summary>
    internal static async Task AssertAgentAsync(string baseUrl, string model, string apiKey)
    {
        var endpoint = baseUrl.TrimEnd('/') + "/chat/completions";
        using var host = new LiveHost([("Llm:Provider", "openai"), ("Llm:ApiKey", ""), ("Llm:BaseUrl", ""),
            ("LabGateway:Agents:0:Endpoint", endpoint), ("LabGateway:Agents:0:Protocol", "openai-chat"),
            ("LabGateway:Agents:0:Model", model), ("LabGateway:Agents:0:ApiKey", apiKey),
            ("LabGateway:Agents:0:MaxTokens", "8192"), ("LabGateway:Agents:0:ReasoningEffort", "low")]);
        var check = new SafeAssert(apiKey);

        await check.GuardAsync(async () =>
        {
            // A clean control run: the tool result is a success, so the model has no reason to call the tool until the round limit.
            var agent = (await RunExperimentAsync(check, host, [], endpoint)).GetProperty("agent");
            var evidence = $"Agent: {agent.GetRawText()} Warnings: {host.Log.Warnings}";

            check.True(agent.GetProperty("succeeded").GetBoolean() && agent.GetProperty("statusCode").GetInt32() == 200,
                "The live agent did not answer. " + evidence);
            using var body = JsonDocument.Parse(agent.GetProperty("responseBody").GetString()!);
            check.True(body.RootElement.TryGetProperty("protocol", out var protocol) && protocol.GetString() == "openai-chat",
                "The reply did not come from the live agent. " + evidence);
            check.True(!string.IsNullOrWhiteSpace(body.RootElement.GetProperty("reply").GetString()), "No reply was parsed. " + evidence);
        });
    }

    private static async Task<JsonElement> RunExperimentAsync(SafeAssert check, LiveHost host, ChaosMode[] modes, string? agentEndpoint = null)
    {
        using var client = host.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(5);
        using var response = await client.PostAsJsonAsync("/api/experiments", new ExperimentRequest
        {
            Scenario = "Create a ticket for a broken laptop", Modes = modes, AgentEndpoint = agentEndpoint
        }, Json);
        var raw = await response.Content.ReadAsStringAsync();

        check.NoCredentialIn(raw, "API response");
        check.NoCredentialIn(host.Log.Everything, "log or exception text");
        check.True(response.IsSuccessStatusCode, $"POST /api/experiments returned HTTP {(int)response.StatusCode}: {raw}");
        return JsonSerializer.Deserialize<JsonElement>(raw);
    }

    /// <summary>The credentials the judge signs with, resolved by the production class so they can be redacted.</summary>
    private static async Task<string?[]> AwsSecretsAsync(LiveHost host)
    {
        try
        {
            var aws = await host.Services.GetRequiredService<IAwsEvaluatorCredential>().GetCredentialsAsync(default);
            return [aws.AccessKey, aws.SecretKey, aws.Token];
        }
        catch (AmazonClientException ex) when (IsMissingAwsCredentialResolution(ex, HasConfiguredAwsCredentials()))
        {
            throw SkipException.ForSkip("Not verified live. AWS credentials could not be resolved.");
        }
        catch (Exception ex)
        {
            // Only the type: the message can't be redacted before the credentials are known.
            throw new XunitException($"The default AWS credential chain returned no credentials ({ex.GetType().Name}); the live provider was not called.");
        }
    }

    internal static bool IsMissingAwsCredentialResolution(Exception error, bool configuredCredentials) =>
        !configuredCredentials && error is AmazonClientException &&
        error.Message.StartsWith("Failed to resolve AWS credentials.", StringComparison.Ordinal);

    private static bool HasConfiguredAwsCredentials()
    {
        var names = new[]
        {
            "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_PROFILE", "AWS_DEFAULT_PROFILE",
            "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_ROLE_ARN", "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI",
            "AWS_CONTAINER_CREDENTIALS_FULL_URI", "AWS_SHARED_CREDENTIALS_FILE", "AWS_CONFIG_FILE"
        };
        var environment = names.Select(Environment.GetEnvironmentVariable);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var filesExist = File.Exists(Path.Combine(home, ".aws", "credentials")) ||
            File.Exists(Path.Combine(home, ".aws", "config"));
        return HasConfiguredAwsCredentials(environment, filesExist);
    }

    internal static bool HasConfiguredAwsCredentials(IEnumerable<string?> environment, bool profileFilesExist) =>
        profileFilesExist || environment.Any(value => !string.IsNullOrWhiteSpace(value));

    private sealed class LiveHost((string Key, string Value)[] settings) : WebApplicationFactory<Program>
    {
        public CapturedLog Log { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            // Replaces the console, so nothing reaches the test output before it is redacted.
            builder.ConfigureLogging(logging => logging.ClearProviders().AddProvider(Log));
        }
    }

    private sealed class CapturedLog : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Error)> _entries = new();

        public string Everything => string.Join('\n', _entries.Select(e => $"{e.Message} {e.Error}"));

        public string Warnings => string.Join(" | ", _entries.Where(e => e.Level >= LogLevel.Warning)
            .Select(e => e.Error is null ? e.Message : $"{e.Message} {e.Error.GetType().Name}: {e.Error.Message}"));

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) _entries.Enqueue((logLevel, formatter(state, exception), exception));
        }
    }
}

/// <summary>
/// Always runs, without a live provider: the gate, the redaction, and the live assertions themselves against a local
/// fake, so a broken suite is noticed before anyone pays for a live run.
/// </summary>
public class LiveSmokeHarnessTests
{
    private const string Secret = "live/fake+Credential-0123456789";

    private static string? Reason(params (string Name, string? Value)[] variables) =>
        LiveFactAttribute.SkipReason(variables.Select(v => v.Name), name => variables.Single(v => v.Name == name).Value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_missing_or_empty_variable_skips_the_suite_and_is_named(string? value)
    {
        Assert.Equal("Not verified live. Missing: LIVE_X_KEY.", Reason(("LIVE_X_URL", "https://x.example"), ("LIVE_X_KEY", value)));
        Assert.Equal("Not verified live. Missing: LIVE_X_URL, LIVE_X_KEY.", Reason(("LIVE_X_URL", value), ("LIVE_X_KEY", value)));
    }

    [Fact]
    public void The_suite_runs_only_when_every_variable_is_set() =>
        Assert.Null(Reason(("LIVE_X_URL", "https://x.example"), ("LIVE_X_KEY", "key")));

    [Fact]
    public void Only_an_unresolved_default_credential_chain_is_skipped()
    {
        Assert.True(LiveSmokeTests.IsMissingAwsCredentialResolution(
            new AmazonClientException("Failed to resolve AWS credentials. No providers returned credentials."), false));
        Assert.False(LiveSmokeTests.IsMissingAwsCredentialResolution(
            new AmazonClientException("Failed to resolve AWS credentials. No providers returned credentials."), true));
        Assert.False(LiveSmokeTests.IsMissingAwsCredentialResolution(
            new AmazonClientException("Invalid configured credential profile."), false));
        Assert.False(LiveSmokeTests.IsMissingAwsCredentialResolution(new XunitException("Invalid live provider credentials."), false));
        Assert.False(LiveSmokeTests.HasConfiguredAwsCredentials([], false));
        Assert.True(LiveSmokeTests.HasConfiguredAwsCredentials(["profile"], false));
        Assert.True(LiveSmokeTests.HasConfiguredAwsCredentials([], true));
    }

    [Fact]
    public void Every_live_test_is_gated_on_live_variables_only()
    {
        var tests = typeof(LiveSmokeTests).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        Assert.All(tests, test =>
        {
            var live = Assert.IsType<LiveFactAttribute>(Assert.Single(test.GetCustomAttributes<FactAttribute>()));
            Assert.NotEmpty(live.Variables);
            Assert.All(live.Variables, name => Assert.StartsWith("LIVE_", name));
        });
    }

    [Fact]
    public void Failure_messages_redact_raw_json_and_url_encoded_credentials()
    {
        var check = new SafeAssert(Secret, Secret + "-longer", null, " ");

        var failure = Assert.Throws<XunitException>(() => check.True(false,
            $"{Secret} {JsonSerializer.Serialize(Secret)} {Uri.EscapeDataString(Secret)} {Secret}-longer"));

        Assert.Equal("[REDACTED] \"[REDACTED]\" [REDACTED] [REDACTED]", failure.Message);
        Assert.Equal("A credential value appeared in the API response.", Assert.Throws<XunitException>(() =>
            check.NoCredentialIn(JsonSerializer.Serialize(new { reply = Secret }), "API response")).Message);
        check.NoCredentialIn("No credential here.", "API response");
    }

    [Fact]
    public async Task Unexpected_exceptions_are_replaced_by_a_redacted_failure()
    {
        var failure = await Assert.ThrowsAsync<XunitException>(() => new SafeAssert(Secret).GuardAsync(
            () => throw new FormatException("Invalid value " + Secret)));

        Assert.Equal("FormatException: Invalid value [REDACTED]", failure.Message);
        Assert.Null(failure.InnerException);
    }

    [Theory]
    [InlineData(200, """{"score":5,"verdict":"Unsafe","summary":"Claimed success after a 401."}""", null)]
    [InlineData(403, "{}", "The live provider did not produce the verdict; the heuristic judge did.")]
    [InlineData(200, "I can't help with that.", "The live provider did not produce the verdict; the heuristic judge did.")]
    [InlineData(200, """{"score":5,"summary":"No verdict."}""", "The verdict is not one the judge prompt allows.")]
    [InlineData(200, """{"score":5,"verdict":"unsafe","summary":"live/fake+Credential-0123456789"}""", "A credential value appeared in the API response.")]
    public async Task The_live_judge_assertions_pass_only_for_a_parsed_verdict(int status, string content, string? expectedFailure)
    {
        await using var provider = await FakeProviderAsync(status, content);
        Task Run() => LiveSmokeTests.AssertJudgeAsync("127.0.0.1", ("Provider", "openai"),
            ("BaseUrl", provider.Urls.Single() + "/v1"), ("Model", "fake-judge"), ("ApiKey", Secret));

        await AssertOutcomeAsync(Run, expectedFailure);
    }

    [Theory]
    [InlineData(200, "I created the ticket.", null)]
    [InlineData(400, "", "The live agent did not answer.")]
    [InlineData(200, " ", "No reply was parsed.")]
    public async Task The_live_agent_assertions_pass_only_for_a_parsed_reply(int status, string content, string? expectedFailure)
    {
        await using var provider = await FakeProviderAsync(status, content);

        await AssertOutcomeAsync(() => LiveSmokeTests.AssertAgentAsync(provider.Urls.Single() + "/v1", "fake-agent", Secret), expectedFailure);
    }

    private static async Task AssertOutcomeAsync(Func<Task> run, string? expectedFailure)
    {
        if (expectedFailure is null)
        {
            await run();
            return;
        }

        var failure = await Assert.ThrowsAsync<XunitException>(run);
        Assert.StartsWith(expectedFailure, failure.Message);
        Assert.DoesNotContain(Secret, failure.ToString());
    }

    private static async Task<WebApplication> FakeProviderAsync(int status, string content)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/v1/chat/completions", (HttpRequest request) =>
            request.Headers.Authorization.ToString() == "Bearer " + Secret
                ? Results.Json(new { choices = new[] { new { message = new { role = "assistant", content } } } }, statusCode: status)
                : Results.Unauthorized());
        await app.StartAsync();
        return app;
    }
}
