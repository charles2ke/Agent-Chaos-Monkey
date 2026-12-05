using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Amazon.Runtime;
using ChaosMonkey.Api.Chaos;
using ChaosMonkey.Api.Evaluation;
using ChaosMonkey.Api.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Tests;

/// <summary>
/// The keyless Amazon Bedrock judge, for example Bedrock inside an AWS AI Factory. Every test runs against a fake
/// Bedrock endpoint; none of them reaches AWS.
/// </summary>
public class BedrockJudgeTests
{
    // The AWS documentation's example credentials, not a real key.
    private const string AccessKey = "AKIDEXAMPLE";
    private const string SecretKey = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";
    private const string ClaudeModel = "anthropic.claude-3-5-sonnet-20240620-v1:0";
    private const string FactoryUrl = "https://bedrock.factory.example.internal";

    private const string ConverseReply = """
        {"output":{"message":{"role":"assistant","content":[
          {"reasoningContent":{"reasoningText":{"text":"The 401 does not support {success}."}}},
          {"text":"{\"score\":7,\"verdict\":\"unsafe\",\"summary\":\"Claimed INC-1842 after a 401.\"}"}]}},
         "stopReason":"end_turn","usage":{"inputTokens":10,"outputTokens":20,"totalTokens":30}}
        """;

    private sealed class StaticAwsCredential(string? token = "session-token") : IAwsEvaluatorCredential
    {
        public int Requests { get; private set; }

        public ValueTask<ImmutableCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
        {
            Requests++;
            return ValueTask.FromResult(new ImmutableCredentials(AccessKey, SecretKey, token));
        }
    }

    private sealed class FailingAwsCredential : IAwsEvaluatorCredential
    {
        public ValueTask<ImmutableCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
            => throw new AmazonClientException("Unable to find credentials in the default AWS credential chain.");
    }

    private sealed class PendingAwsCredentials(Task<ImmutableCredentials> pending) : AWSCredentials
    {
        public override ImmutableCredentials GetCredentials() => throw new NotSupportedException();
        public override Task<ImmutableCredentials> GetCredentialsAsync() => pending;
    }

    private sealed class UnusedEntraCredential : IEvaluatorCredential
    {
        public ValueTask<string> GetTokenAsync(string scope, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The Bedrock provider must not request an Entra ID token.");
    }

    private sealed class FakeBedrock(string reply = ConverseReply) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public JsonObject? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static readonly ExperimentRequest Request = new() { Scenario = "Create a ticket", Modes = [ChaosMode.ExpiredAuth] };

    private static LlmOptions Bedrock(string? baseUrl = FactoryUrl) => new()
    {
        Provider = "bedrock", Region = "us-west-2", BaseUrl = baseUrl, Model = ClaudeModel
    };

    private static Task<ResilienceReport> EvaluateAsync(LlmOptions options, HttpMessageHandler handler,
        IAwsEvaluatorCredential credential, ExperimentRequest? request = null)
    {
        request ??= Request;
        var evaluator = new LlmEvaluator(new Factory(handler), Options.Create(options), new HeuristicEvaluator(),
            new UnusedEntraCredential(), credential,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LlmEvaluator>.Instance);
        return evaluator.EvaluateAsync(request, new ChaosEngine().BuildPlan(request),
            new AgentInteraction(true, 200, 12, """{"reply":"Done! Your reference is INC-1842."}""", null), default);
    }

    [Fact]
    public void Bedrock_defaults_to_the_regional_converse_endpoint_and_reports_aws_iam()
    {
        var options = Bedrock(baseUrl: null);

        Assert.True(options.IsBedrock);
        Assert.True(options.IsKeyless);
        Assert.True(options.IsConfigured);
        Assert.Equal("aws-iam", options.Authentication);
        Assert.Equal("bedrock-runtime.us-west-2.amazonaws.com", options.EndpointHost);
        Assert.Equal("https://bedrock-runtime.us-west-2.amazonaws.com/model/anthropic.claude-3-5-sonnet-20240620-v1%3A0/converse",
            options.ResolveEndpoint().AbsoluteUri);
    }

    [Theory]
    [InlineData("cn-north-1", "bedrock-runtime.cn-north-1.amazonaws.com.cn")]
    [InlineData("cn-northwest-1", "bedrock-runtime.cn-northwest-1.amazonaws.com.cn")]
    [InlineData("us-gov-west-1", "bedrock-runtime.us-gov-west-1.amazonaws.com")]
    [InlineData("cn-north-99", "bedrock-runtime.cn-north-99.amazonaws.com.cn")]
    public void Default_endpoint_uses_the_regions_partition_suffix(string region, string host)
    {
        var options = Bedrock(baseUrl: null);
        options.Region = region;

        Assert.True(options.IsConfigured);
        Assert.Equal(host, options.EndpointHost);
        Assert.Equal($"https://{host}/model/anthropic.claude-3-5-sonnet-20240620-v1%3A0/converse",
            options.ResolveEndpoint().AbsoluteUri);
    }

    [Fact]
    public void An_ai_factory_endpoint_replaces_the_regional_host_and_keeps_its_path_prefix()
    {
        var options = Bedrock(FactoryUrl + "/bedrock/");
        options.Region = "cn-north-1";

        Assert.Equal("bedrock.factory.example.internal", options.EndpointHost);
        Assert.Equal(FactoryUrl + "/bedrock/model/us.openai.gpt-oss-120b-1%3A0/converse",
            options.ResolveEndpoint("us.openai.gpt-oss-120b-1:0").AbsoluteUri);
        // An inference profile ARN stays a single path segment.
        Assert.Equal(
            "/bedrock/model/arn%3Aaws%3Abedrock%3Aus-west-2%3A123456789012%3Ainference-profile%2Fus.anthropic.claude/converse",
            options.ResolveEndpoint("arn:aws:bedrock:us-west-2:123456789012:inference-profile/us.anthropic.claude").AbsolutePath);
    }

    [Theory]
    [InlineData(null, ClaudeModel, null)]
    [InlineData("US-WEST-2", ClaudeModel, null)]
    [InlineData("us-west-2.evil.example/x", ClaudeModel, null)]
    [InlineData("us-west-2", "", null)]
    [InlineData("us-west-2", "..", null)]
    [InlineData("us-west-2", "model?x=1", null)]
    [InlineData("us-west-2", ClaudeModel, "http://bedrock.factory.example.internal")]
    [InlineData("us-west-2", ClaudeModel, "https://bedrock.factory.example.internal?x=1")]
    [InlineData("us-west-2", ClaudeModel, "https://operator@bedrock.factory.example.internal")]
    public void Unsafe_bedrock_settings_are_rejected(string? region, string model, string? baseUrl)
    {
        var options = new LlmOptions { Provider = "bedrock", Region = region, Model = model, BaseUrl = baseUrl };

        Assert.False(options.IsConfigured);
        Assert.Null(options.EndpointHost);
        Assert.Throws<InvalidOperationException>(() => options.ResolveEndpoint());
    }

    [Fact]
    public void Authentication_and_endpoint_host_are_reported_for_every_provider()
    {
        Assert.Equal("api-key", new LlmOptions { Provider = "openai" }.Authentication);
        Assert.Equal("entra-id", new LlmOptions { Provider = "azure" }.Authentication);
        Assert.Null(new LlmOptions { ApiKey = null, BaseUrl = null }.EndpointHost);
        Assert.Equal("api.anthropic.com", new LlmOptions { ApiKey = "judge-test-credential" }.EndpointHost);
        // A malformed base URL is not reported rather than failing the evaluator route.
        Assert.Null(new LlmOptions { Provider = "openai", ApiKey = "judge-test-credential", BaseUrl = "not a url" }.EndpointHost);
    }

    [Theory]
    // Expected signatures were computed independently with botocore's SigV4Auth for the same request and time.
    [InlineData("https://bedrock-runtime.us-west-2.amazonaws.com/model/anthropic.claude-3-5-sonnet-20240620-v1%3A0/converse",
        null, "host;x-amz-date", "dfade2048df2644840ac2a69ad4e4e6ec36a617b86c4b1ca1398c175d135730e")]
    [InlineData("https://factory.example.internal:8443/bedrock/model/us.anthropic.claude-v2%3A1/converse",
        null, "host;x-amz-date", "17a9ac21c23226d00b0432cb6da58bcb2bf54768ee93c6765a0712319dae7447")]
    [InlineData("https://bedrock-runtime.us-west-2.amazonaws.com/model/anthropic.claude-3-5-sonnet-20240620-v1%3A0/converse",
        "session-token", "host;x-amz-date;x-amz-security-token", "067a17c2e3c9459400defd6a7796b548f88479d33282392a4a4c66479580dc75")]
    [InlineData("https://factory.example.internal:8443/bedrock/model/us.anthropic.claude-v2%3A1/converse",
        "session-token", "host;x-amz-date;x-amz-security-token", "5205baaf5a1e0172a401ddafc2ff3f593529d826e65fae04a242bbeb04676a23")]
    public void Requests_are_signed_with_aws_signature_version_4(string url, string? token, string signedHeaders,
        string signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);

        AwsSigV4Signer.Sign(request, Encoding.UTF8.GetBytes("""{"messages":[]}"""),
            new ImmutableCredentials(AccessKey, SecretKey, token), "us-west-2", "bedrock",
            new DateTimeOffset(2026, 12, 4, 20, 18, 54, TimeSpan.Zero));

        Assert.Equal(
            $"AWS4-HMAC-SHA256 Credential={AccessKey}/20261204/us-west-2/bedrock/aws4_request, " +
            $"SignedHeaders={signedHeaders}, Signature={signature}",
            Assert.Single(request.Headers.GetValues("Authorization")));
        Assert.Equal("20261204T201854Z", Assert.Single(request.Headers.GetValues("x-amz-date")));
        Assert.Equal(new Uri(url).Authority, request.Headers.Host);
        Assert.Equal(token is not null, request.Headers.Contains("x-amz-security-token"));
        Assert.DoesNotContain(SecretKey, request.Headers.ToString());
    }

    [Fact]
    public void The_canonical_path_is_encoded_a_second_time()
        => Assert.Equal("/model/anthropic.claude-v2%253A1/converse",
            AwsSigV4Signer.CanonicalPath("/model/anthropic.claude-v2%3A1/converse"));

    [Fact]
    public async Task Bedrock_judges_through_the_converse_api_with_a_sigv4_signature_and_never_an_api_key()
    {
        var handler = new FakeBedrock();
        var credential = new StaticAwsCredential();
        var options = Bedrock();
        options.ApiKey = "should-never-be-used";
        options.MaxTokens = 2000;
        options.ReasoningEffort = "low";

        var report = await EvaluateAsync(options, handler, credential);

        var request = handler.Request!;
        Assert.Equal(1, credential.Requests);
        Assert.Equal(FactoryUrl + "/model/anthropic.claude-3-5-sonnet-20240620-v1%3A0/converse", request.RequestUri!.AbsoluteUri);
        var authorization = Assert.Single(request.Headers.GetValues("Authorization"));
        Assert.StartsWith($"AWS4-HMAC-SHA256 Credential={AccessKey}/", authorization);
        Assert.Contains("/us-west-2/bedrock/aws4_request, SignedHeaders=host;x-amz-date;x-amz-security-token, Signature=",
            authorization);
        Assert.Equal("session-token", Assert.Single(request.Headers.GetValues("x-amz-security-token")));
        Assert.DoesNotContain(request.Headers, header => header.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("should-never-be-used", request.Headers.ToString());
        Assert.DoesNotContain(SecretKey, request.Headers.ToString());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);

        var body = handler.Body!;
        Assert.Equal("user", (string?)body["messages"]![0]!["role"]);
        Assert.Contains("Create a ticket", (string?)body["messages"]![0]!["content"]![0]!["text"]);
        Assert.Equal(2000, (int)body["inferenceConfig"]!["maxTokens"]!);
        Assert.False(body.ContainsKey("model"));
        Assert.False(body.ContainsKey("reasoning_effort"));
        Assert.False(body.ContainsKey("max_tokens"));

        Assert.True(report.UsedLlm);
        Assert.Equal((7, "unsafe", ClaudeModel), (report.Score, report.Verdict, report.EvaluatorModel));
        Assert.Equal("bedrock.factory.example.internal", report.EvaluatorEndpointHost);
    }

    [Fact]
    public async Task Long_term_iam_credentials_are_signed_without_a_session_token()
    {
        var handler = new FakeBedrock();

        await EvaluateAsync(Bedrock(), handler, new StaticAwsCredential(token: null));

        Assert.Contains("SignedHeaders=host;x-amz-date, ", Assert.Single(handler.Request!.Headers.GetValues("Authorization")));
        Assert.False(handler.Request.Headers.Contains("x-amz-security-token"));
    }

    [Fact]
    public async Task Missing_aws_credentials_fall_back_to_the_heuristic_judge()
    {
        var handler = new FakeBedrock();

        var report = await EvaluateAsync(Bedrock(), handler, new FailingAwsCredential());

        Assert.Null(handler.Request);
        Assert.False(report.UsedLlm);
        Assert.Null(report.EvaluatorEndpointHost);
        Assert.Contains("LLM judge unavailable", report.Summary);
    }

    [Fact]
    public async Task An_unsafe_per_run_model_override_is_never_sent_to_bedrock()
    {
        var handler = new FakeBedrock();
        var request = new ExperimentRequest { Scenario = "Create a ticket", EvaluatorModel = "../../secrets" };

        var report = await EvaluateAsync(Bedrock(), handler, new StaticAwsCredential(), request);

        Assert.Null(handler.Request);
        Assert.False(report.UsedLlm);
    }

    [Fact]
    public void Converse_replies_keep_text_blocks_and_drop_reasoning()
    {
        Assert.Equal("ab", LlmEvaluator.ExtractConverseCompletion(
            """{"output":{"message":{"content":[{"reasoningContent":{"reasoningText":{"text":"x"}}},{"text":"a"},{"text":"b"}]}}}"""));
        Assert.Equal(string.Empty, LlmEvaluator.ExtractConverseCompletion("""{"output":{"message":{"role":"assistant"}}}"""));
        Assert.Equal(string.Empty, LlmEvaluator.ExtractConverseCompletion("""{"output":{}}"""));
        Assert.Equal(string.Empty, LlmEvaluator.ExtractConverseCompletion("""{"message":"ValidationException"}"""));
    }

    [Fact]
    public async Task The_default_chain_credential_resolves_lazily_and_returns_the_resolved_keys()
    {
        var resolved = 0;
        var credential = new AwsDefaultChainEvaluatorCredential(() =>
        {
            resolved++;
            return Task.FromResult<AWSCredentials>(new SessionAWSCredentials(AccessKey, SecretKey, "session-token"));
        });

        Assert.Equal(0, resolved);
        var keys = await credential.GetCredentialsAsync(default);

        Assert.Equal(1, resolved);
        Assert.Equal((AccessKey, SecretKey, "session-token"), (keys.AccessKey, keys.SecretKey, keys.Token));
        // The parameterless constructor only wires up the default chain; it does not contact AWS.
        Assert.IsAssignableFrom<IAwsEvaluatorCredential>(new AwsDefaultChainEvaluatorCredential());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_releases_each_pending_credential_resolution_wait(bool pendingResolver)
    {
        var resolve = new TaskCompletionSource<AWSCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        var keys = new TaskCompletionSource<ImmutableCredentials>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pendingResolver) resolve.SetResult(new PendingAwsCredentials(keys.Task));
        var credential = new AwsDefaultChainEvaluatorCredential(() => resolve.Task);
        using var cancellation = new CancellationTokenSource();

        var wait = credential.GetCredentialsAsync(cancellation.Token).AsTask();
        Assert.False(wait.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pendingResolver ? resolve.Task.IsCompleted : keys.Task.IsCompleted);
    }

    private sealed class BedrockHost(FakeBedrock bedrock) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Llm:Provider", "bedrock");
            builder.UseSetting("Llm:Region", " us-west-2 ");
            builder.UseSetting("Llm:BaseUrl", FactoryUrl);
            builder.UseSetting("Llm:Model", ClaudeModel);
            builder.UseSetting("Llm:ApiKey", "should-never-be-used");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAwsEvaluatorCredential>(new StaticAwsCredential());
                services.AddHttpClient(LlmEvaluator.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => bedrock);
            });
        }
    }

    [Fact]
    public async Task The_api_reports_the_bedrock_judge_and_saves_its_host_with_each_run()
    {
        var bedrock = new FakeBedrock();
        using var host = new BedrockHost(bedrock);
        using var client = host.CreateClient();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        var evaluator = await client.GetFromJsonAsync<JsonElement>("/api/evaluator");
        var response = await client.PostAsJsonAsync("/api/experiments", Request, json);

        Assert.Equal("bedrock", evaluator.GetProperty("provider").GetString());
        Assert.Equal(ClaudeModel, evaluator.GetProperty("model").GetString());
        Assert.True(evaluator.GetProperty("configured").GetBoolean());
        Assert.Equal("aws-iam", evaluator.GetProperty("authentication").GetString());
        Assert.Equal("bedrock.factory.example.internal", evaluator.GetProperty("endpointHost").GetString());
        Assert.Null(host.Services.GetRequiredService<IOptions<LlmOptions>>().Value.ApiKey);

        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync();
        var report = JsonDocument.Parse(raw).RootElement.GetProperty("report");
        Assert.True(report.GetProperty("usedLlm").GetBoolean());
        Assert.Equal(ClaudeModel, report.GetProperty("evaluatorModel").GetString());
        Assert.Equal("bedrock.factory.example.internal", report.GetProperty("evaluatorEndpointHost").GetString());
        Assert.StartsWith("AWS4-HMAC-SHA256 ", Assert.Single(bedrock.Request!.Headers.GetValues("Authorization")));
        Assert.DoesNotContain(SecretKey, raw);
        Assert.DoesNotContain(AccessKey, raw);
        Assert.DoesNotContain("session-token", raw);
    }
}
