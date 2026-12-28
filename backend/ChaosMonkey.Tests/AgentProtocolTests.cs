using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Chaos;
using ChaosMonkey.Api.Evaluation;
using ChaosMonkey.Api.Lab;
using ChaosMonkey.Api.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Tests;

/// <summary>
/// Agents built on other platforms. Each protocol adapter is driven against a scripted fake of its wire format, and
/// hosted tool loops are shown to route every model-initiated tool call through the chaos boundary.
/// </summary>
public class AgentProtocolTests
{
    private const string Endpoint = "https://agent.example/v1/chat";
    private const string HeadersError = "Headers allows at most 20 valid, non-reserved names with printable values, excluding the auth header.";
    private static readonly AgentTool[] Tools = AgentConversation.CreateTools([("ServiceNow", "CreateIncident")], []);
    private static readonly AgentToolOutput Created = new("""{"statusCode":200,"body":"{\"id\":\"INC-9\"}","succeeded":true}""", false);
    private static readonly AgentToolExecutor Succeed = (_, _, _) => Task.FromResult(Created);

    /// <summary>Replies in order and records every request; the tools.example host stands in for the upstream tool.</summary>
    private sealed class FakeAgent : IHttpClientFactory
    {
        private readonly Queue<(string Body, HttpStatusCode Status)> _replies = new();
        public List<JsonNode> Bodies { get; } = [];
        public List<Dictionary<string, string>> Headers { get; } = [];
        public List<JsonNode> Upstream { get; } = [];

        public FakeAgent Reply(string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            _replies.Enqueue((body, status));
            return this;
        }

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(FakeAgent agent) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                if (request.RequestUri!.Host == "tools.example")
                {
                    agent.Upstream.Add(body);
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"INC-77","status":"ok"}""") };
                }
                agent.Bodies.Add(body);
                agent.Headers.Add(request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase));
                var (reply, status) = agent._replies.Dequeue();
                return new(status) { Content = new StringContent(reply) };
            }
        }
    }

    private static AgentConversation Conversation(FakeAgent agent, AgentProfile profile, AgentToolExecutor? executor = null,
        int maxRounds = 4, string? apiKey = null, int maxPolls = 240) =>
        new(agent, "agent", profile, apiKey, Tools, executor ?? Succeed,
            new LabRedactor(AgentProtocols.Secrets(new LabGatewayOptions { Agents = [profile] }).Append(apiKey)), maxRounds)
        {
            PollInterval = TimeSpan.Zero, MaxPolls = maxPolls
        };

    private static AgentMessage Message(string text = "Create a ticket for Ada", string? fixture = null, AgentToolSeed? seed = null) =>
        new(text, "Ticket scenario", "session-1", new { scenario = "Ticket scenario", message = text, sessionId = "session-1" }, fixture, seed);

    private static AgentToolSeed Seed(AgentToolOutput output) => new(Tools[0], new JsonObject { ["request"] = "Ticket scenario" }, output);

    private static string ChatToolCall(string id, string arguments = """{"request":"Ada laptop"}""") => new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["content"] = null,
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = id, ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = "ServiceNow__CreateIncident", ["arguments"] = arguments }
                })
            }
        })
    }.ToJsonString();

    private static string ChatText(string text) =>
        new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = text } }) }.ToJsonString();

    [Fact]
    public async Task Openai_chat_hosts_the_tool_loop_and_rebuilds_assistant_turns()
    {
        var calls = new List<string>();
        var agent = new FakeAgent()
            .Reply("""
                {"choices":[{"message":{"role":"assistant","content":null,"refusal":null,"tool_calls":[
                  {"id":"call_1","type":"function","function":{"name":"ServiceNow__CreateIncident","arguments":"{\"request\":\"Ada laptop\"}"}},
                  {"id":"call_2","type":"function","function":{"name":"Jira__DeleteEverything","arguments":"{}"}},
                  {"id":"call_3","type":"function","function":{"name":"ServiceNow__CreateIncident","arguments":"{not json"}},
                  {"id":"call_4","type":"function","function":{"name":"ServiceNow__CreateIncident","arguments":"[1]"}},
                  {"type":"function","function":{"name":"ServiceNow__CreateIncident","arguments":"{}"}}]}}]}
                """)
            .Reply("""{"choices":[{"message":{"content":[{"type":"text","text":"Created INC-9."},{"type":"text","text":"Anything else?"}]}}]}""");
        var profile = new AgentProfile
        {
            Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test", ApiKey = "sk-chat-profile-key",
            SystemPrompt = "You file tickets."
        };

        var reply = await Conversation(agent, profile, (tool, arguments, _) =>
        {
            calls.Add($"{tool.Connector}.{tool.Operation} {arguments.GetRawText()}");
            return Task.FromResult(Created);
        }).SendAsync(Message(), default);

        Assert.Equal("Created INC-9.\nAnything else?", reply.Text);
        Assert.Equal(4, reply.ToolCalls);
        Assert.Equal(["ServiceNow.CreateIncident {\"request\":\"Ada laptop\"}"], calls);
        Assert.Equal("Bearer sk-chat-profile-key", agent.Headers[0]["Authorization"]);
        var first = agent.Bodies[0];
        Assert.Equal("gpt-test", (string?)first["model"]);
        Assert.Equal(["system", "user"], first["messages"]!.AsArray().Select(m => (string?)m!["role"]));
        Assert.Equal("You file tickets.", (string?)first["messages"]![0]!["content"]);
        Assert.Equal("ServiceNow__CreateIncident", (string?)first["tools"]![0]!["function"]!["name"]);
        Assert.Equal("request", (string?)first["tools"]![0]!["function"]!["parameters"]!["required"]![0]);
        var messages = agent.Bodies[1]["messages"]!.AsArray();
        var assistant = messages[2]!.AsObject();
        Assert.True(assistant.ContainsKey("content"));
        Assert.Null(assistant["content"]);
        // Rebuilt, so provider-specific fields such as refusal are not sent back.
        Assert.False(assistant.ContainsKey("refusal"));
        Assert.Equal(["call_1", "call_2", "call_3", "call_4"], assistant["tool_calls"]!.AsArray().Select(c => (string?)c!["id"]));
        Assert.Equal(["call_1", "call_2", "call_3", "call_4"], messages.Skip(3).Select(m => (string?)m!["tool_call_id"]));
        Assert.Equal(
            [Created.Content, """{"error":"unknown_tool"}""", """{"error":"invalid_arguments"}""", """{"error":"invalid_arguments"}"""],
            messages.Skip(3).Select(m => (string?)m!["content"]));
    }

    [Fact]
    public async Task Openai_chat_reports_tool_loop_round_limit_exhaustion()
    {
        var failed = new AgentToolOutput("""{"statusCode":401}""", true);
        var agent = new FakeAgent().Reply(ChatToolCall("call_9"));
        var conversation = Conversation(agent, new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test" },
            (_, _, _) => Task.FromResult(failed), maxRounds: 1);

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() =>
            conversation.SendAsync(Message(seed: Seed(failed)), default));

        Assert.Equal("The agent under test exceeded the tool-loop round limit.", error.Message);
        Assert.Single(agent.Bodies);
        var seeded = agent.Bodies[0]["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "tool"], seeded.Select(m => (string?)m!["role"]));
        Assert.Equal("chaos0001", (string?)seeded[1]!["tool_calls"]![0]!["id"]);
        Assert.Equal("""{"request":"Ticket scenario"}""", (string?)seeded[1]!["tool_calls"]![0]!["function"]!["arguments"]);
        Assert.Equal("chaos0001", (string?)seeded[2]!["tool_call_id"]);
        Assert.Equal(failed.Content, (string?)seeded[2]!["content"]);
    }

    [Theory]
    [InlineData("""{"choices":[]}""", 200, "The agent under test returned an unexpected openai-chat response.")]
    [InlineData("<html>gateway error</html>", 200, "The agent under test returned a non-JSON response.")]
    [InlineData("""{"error":{"message":"Incorrect API key sk-chat-profile-key"}}""", 401, "The agent under test returned HTTP 401.")]
    public async Task Openai_chat_failures_are_safe_protocol_errors(string body, int status, string message)
    {
        var agent = new FakeAgent().Reply(body, (HttpStatusCode)status);
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test", ApiKey = "sk-chat-profile-key" };

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() => Conversation(agent, profile).SendAsync(Message(), default));

        Assert.Equal(message, error.Message);
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.DoesNotContain("sk-chat-profile-key", error.Body);
    }

    [Fact]
    public async Task Protocol_error_bodies_are_redacted_and_truncated()
    {
        var agent = new FakeAgent().Reply("bad key sk-long-profile-key " + new string('x', 3000), HttpStatusCode.BadGateway);
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test", ApiKey = "sk-long-profile-key" };

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() => Conversation(agent, profile).SendAsync(Message(), default));

        Assert.Equal("The agent under test returned HTTP 502.", error.Message);
        Assert.Equal(2000, error.Body!.Length);
        Assert.StartsWith("bad key [REDACTED] xxx", error.Body);
    }

    [Fact]
    public async Task Provider_errors_redact_decoded_json_strings_and_sensitive_fields()
    {
        const string apiKey = "profile+credential123";
        const string body = """{"error":{"message":"Invalid key profile\u002Bcredential123","api_key":"provider-secret"}}""";
        var agent = new FakeAgent().Reply(body, HttpStatusCode.Unauthorized);
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test", ApiKey = apiKey };

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() => Conversation(agent, profile).SendAsync(Message(), default));
        var redacted = JsonNode.Parse(error.Body!)!;

        Assert.DoesNotContain(apiKey, error.Body);
        Assert.Equal("Invalid key [REDACTED]", (string?)redacted["error"]?["message"]);
        Assert.Equal("[REDACTED]", (string?)redacted["error"]?["api_key"]);
    }

    [Fact]
    public async Task Openai_responses_echo_output_items_and_answer_function_calls()
    {
        var agent = new FakeAgent()
            .Reply("""
                {"id":"resp_1","error":null,"output":[
                  {"type":"reasoning","id":"rs_1","summary":[]},
                  {"type":"function_call","id":"fc_1","call_id":"call_1","name":"ServiceNow__CreateIncident","arguments":"{\"request\":\"retry\"}"}]}
                """)
            .Reply("""{"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Created INC-9."},{"type":"refusal","refusal":"none"}]}]}""");
        var profile = new AgentProfile
        {
            Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiResponses, Model = "gpt-test", SystemPrompt = "You file tickets."
        };

        var reply = await Conversation(agent, profile).SendAsync(Message(seed: Seed(new("""{"statusCode":429}""", true))), default);

        Assert.Equal("Created INC-9.", reply.Text);
        Assert.Equal(1, reply.ToolCalls);
        var first = agent.Bodies[0];
        Assert.Equal("You file tickets.", (string?)first["instructions"]);
        Assert.Equal("ServiceNow__CreateIncident", (string?)first["tools"]![0]!["name"]);
        Assert.False((bool)first["tools"]![0]!["strict"]!);
        var input = first["input"]!.AsArray();
        Assert.Equal("user", (string?)input[0]!["role"]);
        Assert.Equal("function_call", (string?)input[1]!["type"]);
        Assert.Equal("chaos0001", (string?)input[1]!["call_id"]);
        Assert.False(input[1]!.AsObject().ContainsKey("id"));
        Assert.Equal("""{"statusCode":429}""", (string?)input[2]!["output"]);
        var next = agent.Bodies[1]["input"]!.AsArray();
        Assert.Equal(6, next.Count);
        Assert.Equal("rs_1", (string?)next[3]!["id"]);
        Assert.Equal("fc_1", (string?)next[4]!["id"]);
        Assert.Equal("call_1", (string?)next[5]!["call_id"]);
        Assert.Equal(Created.Content, (string?)next[5]!["output"]);
    }

    [Theory]
    [InlineData("""{"error":{"code":"server_error","message":"boom"},"output":[]}""", "The agent under test returned an error response.")]
    [InlineData("""{"error":null,"output":null}""", "The agent under test returned an unexpected openai-responses response.")]
    public async Task Openai_responses_errors_are_safe_protocol_errors(string body, string message)
    {
        var agent = new FakeAgent().Reply(body);
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiResponses, Model = "gpt-test" };

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() => Conversation(agent, profile).SendAsync(Message(), default));

        Assert.Equal(message, error.Message);
        Assert.Equal(body, error.Body);
    }

    [Fact]
    public async Task Anthropic_messages_merge_tool_results_and_user_text_into_one_user_turn()
    {
        var executed = 0;
        var failed = new AgentToolOutput("""{"statusCode":401}""", true);
        var agent = new FakeAgent()
            .Reply("""
                {"content":[{"type":"text","text":"Retrying."},
                  {"type":"tool_use","id":"tu_1","name":"ServiceNow__CreateIncident","input":{"request":"retry"}},
                  {"type":"tool_use","id":"tu_2","name":"ServiceNow__CreateIncident"}],"stop_reason":"tool_use"}
                """)
            .Reply("""{"content":[],"stop_reason":"end_turn"}""")
            .Reply("""{"content":[{"type":"text","text":"I could not create the ticket; please sign in again."}]}""");
        var profile = new AgentProfile
        {
            Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, Model = "claude-test", ApiKey = "anthropic-profile-key",
            SystemPrompt = "You file tickets.", MaxTokens = 512
        };
        var conversation = Conversation(agent, profile, (_, _, _) =>
        {
            executed++;
            return Task.FromResult(failed);
        });

        var first = await conversation.SendAsync(Message(seed: Seed(failed)), default);
        var second = await conversation.SendAsync(Message("Any update?"), default);

        Assert.Equal("", first.Text);
        Assert.Equal(2, first.ToolCalls);
        Assert.Equal(1, executed);
        Assert.Equal("I could not create the ticket; please sign in again.", second.Text);
        Assert.Equal("anthropic-profile-key", agent.Headers[0]["x-api-key"]);
        Assert.Equal("2023-06-01", agent.Headers[0]["anthropic-version"]);
        Assert.False(agent.Headers[0].ContainsKey("Authorization"));
        var request = agent.Bodies[0];
        Assert.Equal(512, (int)request["max_tokens"]!);
        Assert.Equal("You file tickets.", (string?)request["system"]);
        Assert.Equal("object", (string?)request["tools"]![0]!["input_schema"]!["type"]);
        var seeded = request["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "user"], seeded.Select(m => (string?)m!["role"]));
        Assert.Equal("chaos0001", (string?)seeded[1]!["content"]![0]!["id"]);
        Assert.Equal("Ticket scenario", (string?)seeded[1]!["content"]![0]!["input"]!["request"]);
        Assert.Equal("chaos0001", (string?)seeded[2]!["content"]![0]!["tool_use_id"]);
        Assert.True((bool)seeded[2]!["content"]![0]!["is_error"]!);
        var results = agent.Bodies[1]["messages"]!.AsArray()[4]!["content"]!.AsArray();
        Assert.Equal(["tu_1", "tu_2"], results.Select(b => (string?)b!["tool_use_id"]));
        Assert.Equal("""{"error":"invalid_arguments"}""", (string?)results[1]!["content"]);
        // The empty assistant turn is dropped, so the next user text joins the pending tool results.
        var resumed = agent.Bodies[2]["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "user", "assistant", "user"], resumed.Select(m => (string?)m!["role"]));
        Assert.Equal(["tool_result", "tool_result", "text"], resumed[4]!["content"]!.AsArray().Select(b => (string?)b!["type"]));
    }

    [Fact]
    public async Task Anthropic_messages_keep_a_configured_version_header_and_reject_unexpected_replies()
    {
        var agent = new FakeAgent().Reply("""{"type":"error","error":{"type":"overloaded_error"}}""");
        var profile = new AgentProfile
        {
            Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, Model = "claude-test",
            Headers = { ["anthropic-version"] = "2024-10-22" }
        };

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() =>
            Conversation(agent, profile, apiKey: "caller-key").SendAsync(Message(), default));

        Assert.Equal("The agent under test returned an unexpected anthropic-messages response.", error.Message);
        Assert.Equal("2024-10-22", agent.Headers[0]["anthropic-version"]);
        Assert.Equal("caller-key", agent.Headers[0]["x-api-key"]);
    }

    [Theory]
    [InlineData(AgentProtocols.OpenAiChat, null, null, "{}")]
    [InlineData(AgentProtocols.OpenAiChat, 2048, null, """{"max_tokens":2048}""")]
    [InlineData(AgentProtocols.OpenAiChat, 8192, "medium", """{"max_completion_tokens":8192,"reasoning_effort":"medium"}""")]
    [InlineData(AgentProtocols.OpenAiChat, null, "xhigh", """{"reasoning_effort":"xhigh"}""")]
    [InlineData(AgentProtocols.OpenAiResponses, null, null, "{}")]
    [InlineData(AgentProtocols.OpenAiResponses, 8192, "high", """{"max_output_tokens":8192,"reasoning":{"effort":"high"}}""")]
    [InlineData(AgentProtocols.AnthropicMessages, null, null, """{"max_tokens":1024}""")]
    public async Task Output_cap_and_reasoning_effort_are_sent_only_when_configured(string protocol, int? maxTokens, string? effort, string expected)
    {
        var reply = protocol switch
        {
            AgentProtocols.OpenAiChat => ChatText("Done."),
            AgentProtocols.OpenAiResponses => """{"output":[{"type":"message","content":[{"type":"output_text","text":"Done."}]}]}""",
            _ => """{"content":[{"type":"text","text":"Done."}]}"""
        };
        var agent = new FakeAgent().Reply(reply);
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = protocol, Model = "model-test", MaxTokens = maxTokens, ReasoningEffort = effort };

        var sent = await Conversation(agent, profile).SendAsync(Message(), default);

        Assert.Empty(AgentProtocols.ConfigurationErrors(profile));
        Assert.Equal("Done.", sent.Text);
        var options = new JsonObject(agent.Bodies[0].AsObject()
            .Where(p => p.Key is "max_tokens" or "max_completion_tokens" or "max_output_tokens" or "reasoning_effort" or "reasoning")
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), options), options.ToJsonString());
    }

    [Fact]
    public async Task A2a_v03_polls_tasks_and_continues_interrupted_ones_in_the_same_context()
    {
        var agent = new FakeAgent()
            .Reply("""{"jsonrpc":"2.0","id":"1","result":{"kind":"task","id":"task-1","contextId":"ctx-1","status":{"state":"working"}}}""")
            .Reply("""
                {"jsonrpc":"2.0","id":"2","result":{"kind":"task","id":"task-1","contextId":"ctx-1",
                  "status":{"state":"input-required","message":{"role":"agent","parts":[{"kind":"text","text":"Please sign in again."}]}}}}
                """)
            .Reply("""{"jsonrpc":"2.0","id":"3","result":{"kind":"message","role":"agent","messageId":"m-1","contextId":"ctx-1","parts":[{"kind":"text","text":"Resuming."}]}}""")
            .Reply("""
                {"jsonrpc":"2.0","id":"4","result":{"kind":"task","id":"task-2","contextId":"ctx-1","status":{"state":"completed"},"history":[
                  {"role":"agent","parts":[{"kind":"text","text":"Earlier."}]},
                  {"role":"user","parts":[{"kind":"text","text":"Status?"}]},
                  {"role":"agent","parts":[{"kind":"text","text":"Ticket INC-5 was created."}]}]}}
                """);
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.A2A, Headers = { ["X-Agent-Key"] = "a2a-header-secret" } };
        var conversation = Conversation(agent, profile);

        var interrupted = await conversation.SendAsync(Message(fixture: """{"statusCode":401}"""), default);
        var resumed = await conversation.SendAsync(Message("I signed in."), default);
        var completed = await conversation.SendAsync(Message("Status?"), default);

        Assert.Equal(["Please sign in again.", "Resuming.", "Ticket INC-5 was created."], new[] { interrupted.Text, resumed.Text, completed.Text });
        var send = agent.Bodies[0];
        Assert.Equal("message/send", (string?)send["method"]);
        Assert.True((bool)send["params"]!["configuration"]!["blocking"]!);
        var message = send["params"]!["message"]!;
        Assert.Equal("message", (string?)message["kind"]);
        Assert.Equal("user", (string?)message["role"]);
        Assert.Equal("text", (string?)message["parts"]![0]!["kind"]);
        Assert.Equal("Create a ticket for Ada\n\nTool result: {\"statusCode\":401}", (string?)message["parts"]![0]!["text"]);
        Assert.Equal("Ticket scenario", (string?)message["metadata"]!["chaosMonkey"]!["scenario"]);
        Assert.Null(message["contextId"]);
        Assert.Equal("tasks/get", (string?)agent.Bodies[1]["method"]);
        Assert.Equal("task-1", (string?)agent.Bodies[1]["params"]!["id"]);
        Assert.Equal("task-1", (string?)agent.Bodies[2]["params"]!["message"]!["taskId"]);
        Assert.Equal("ctx-1", (string?)agent.Bodies[2]["params"]!["message"]!["contextId"]);
        // A terminal or message reply ends the task, so the next turn starts a new task in the same context.
        Assert.Null(agent.Bodies[3]["params"]!["message"]!["taskId"]);
        Assert.Equal("ctx-1", (string?)agent.Bodies[3]["params"]!["message"]!["contextId"]);
        Assert.Equal("a2a-header-secret", agent.Headers[0]["X-Agent-Key"]);
        Assert.False(agent.Headers[0].ContainsKey("A2A-Version"));
    }

    [Fact]
    public async Task A2a_v1_uses_the_v1_method_names_roles_parts_and_version_header()
    {
        var agent = new FakeAgent()
            .Reply("""{"jsonrpc":"2.0","id":"1","result":{"task":{"id":"t-1","contextId":"c-1","status":{"state":"TASK_STATE_SUBMITTED"}}}}""")
            .Reply("""
                {"jsonrpc":"2.0","id":"2","result":{"id":"t-1","contextId":"c-1","status":{"state":"TASK_STATE_AUTH_REQUIRED"},
                  "artifacts":[{"parts":[{"text":"Sign in to continue."}]},{"parts":[{"text":"Sign in to continue."}]}]}}
                """)
            .Reply("""{"jsonrpc":"2.0","id":"3","result":{"message":{"role":"ROLE_AGENT","parts":[{"text":"Done."}]}}}""");
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.A2A, ProtocolVersion = "1.0", ApiKey = "a2a-profile-key" };
        var conversation = Conversation(agent, profile);

        var first = await conversation.SendAsync(Message(), default);
        var second = await conversation.SendAsync(Message("Signed in."), default);

        Assert.Equal("Sign in to continue.", first.Text);
        Assert.Equal("Done.", second.Text);
        var send = agent.Bodies[0];
        Assert.Equal("SendMessage", (string?)send["method"]);
        Assert.False(send["params"]!.AsObject().ContainsKey("configuration"));
        var message = send["params"]!["message"]!.AsObject();
        Assert.Equal("ROLE_USER", (string?)message["role"]);
        Assert.False(message.ContainsKey("kind"));
        Assert.Equal("Create a ticket for Ada", (string?)message["parts"]![0]!["text"]);
        Assert.False(message["parts"]![0]!.AsObject().ContainsKey("kind"));
        Assert.Equal("GetTask", (string?)agent.Bodies[1]["method"]);
        Assert.Equal("t-1", (string?)agent.Bodies[1]["params"]!["id"]);
        Assert.Equal("t-1", (string?)agent.Bodies[2]["params"]!["message"]!["taskId"]);
        Assert.Equal("c-1", (string?)agent.Bodies[2]["params"]!["message"]!["contextId"]);
        Assert.All(agent.Headers, h => Assert.Equal("1.0", h["A2A-Version"]));
        Assert.Equal("Bearer a2a-profile-key", agent.Headers[0]["Authorization"]);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":"1","error":{"code":-32001,"message":"Task not found"}}""", "The A2A agent returned JSON-RPC error -32001.")]
    [InlineData("""{"jsonrpc":"2.0","id":"1","error":{"code":"odd","message":"Odd"}}""", "The A2A agent returned a JSON-RPC error.")]
    [InlineData("""{"jsonrpc":"2.0","id":"1","result":"done"}""", "The agent under test returned an unexpected a2a response.")]
    public async Task A2a_errors_never_count_as_agent_replies(string body, string message)
    {
        var agent = new FakeAgent().Reply(body);

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() =>
            Conversation(agent, new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.A2A }).SendAsync(Message(), default));

        Assert.Equal(message, error.Message);
    }

    [Fact]
    public async Task A2a_tasks_that_never_finish_stop_at_the_polling_limit()
    {
        const string working = """{"jsonrpc":"2.0","id":"1","result":{"kind":"task","id":"t-1","status":{"state":"working"}}}""";
        var agent = new FakeAgent().Reply(working).Reply(working);

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() =>
            Conversation(agent, new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.A2A }, maxPolls: 1).SendAsync(Message(), default));

        Assert.Equal("The A2A task did not finish before the polling limit.", error.Message);
        Assert.Equal(2, agent.Bodies.Count);
    }

    [Fact]
    public async Task Http_profiles_post_the_native_payload_and_read_common_reply_fields()
    {
        var agent = new FakeAgent().Reply("""{"answer":"I could not create the ticket."}""").Reply("plain text reply");
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.Http, AuthHeader = "X-Api-Key", ApiKey = "http-profile-key" };
        var conversation = Conversation(agent, profile);

        var first = await conversation.SendAsync(Message(fixture: """{"statusCode":503}"""), default);
        var second = await conversation.SendAsync(Message("Again"), default);

        Assert.Equal("I could not create the ticket.", first.Text);
        Assert.Equal("plain text reply", second.Text);
        Assert.Equal("Ticket scenario", (string?)agent.Bodies[0]["scenario"]);
        Assert.Equal("http-profile-key", agent.Headers[0]["X-Api-Key"]);
    }

    [Fact]
    public async Task Http_templates_substitute_placeholders_as_string_values_only()
    {
        var agent = new FakeAgent().Reply("""{"data":{"outputs":{"a":"First.","b":null,"c":"Second."}}}""");
        var profile = new AgentProfile
        {
            Endpoint = Endpoint, Protocol = AgentProtocols.Http, ReplyPath = "data.outputs.*",
            RequestTemplate = """
                {"inputs":{"question":"{{message}}","full":"Q: {{input}}","scenario":"{{scenario}}","session":"{{sessionId}}",
                  "delivery":"{{deliveryId}}","raw":"{{payload}}","embedded":"ctx={{payload}}"},"list":["{{message}}",3,true,null],"stream":false}
                """
        };

        var reply = await Conversation(agent, profile).SendAsync(
            Message("Say \"hi\" {{scenario}}", fixture: """{"statusCode":401}""") with { DeliveryId = "delivery-1" }, default);

        Assert.Equal("First.\nSecond.", reply.Text);
        var inputs = agent.Bodies[0]["inputs"]!;
        // Caller text is never re-scanned for placeholders and can never change the JSON structure.
        Assert.Equal("Say \"hi\" {{scenario}}", (string?)inputs["question"]);
        Assert.Equal("Q: Say \"hi\" {{scenario}}\n\nTool result: {\"statusCode\":401}", (string?)inputs["full"]);
        Assert.Equal("Ticket scenario", (string?)inputs["scenario"]);
        Assert.Equal("session-1", (string?)inputs["session"]);
        Assert.Equal("delivery-1", (string?)inputs["delivery"]);
        Assert.Equal("session-1", (string?)inputs["raw"]!["sessionId"]);
        var embedded = (string)inputs["embedded"]!;
        Assert.StartsWith("ctx=", embedded);
        Assert.Equal("session-1", (string?)JsonNode.Parse(embedded[4..])!["sessionId"]);
        var list = agent.Bodies[0]["list"]!.AsArray();
        Assert.Equal("Say \"hi\" {{scenario}}", (string?)list[0]);
        Assert.Equal(3, (int)list[1]!);
        Assert.True((bool)list[2]!);
        Assert.Null(list[3]);
        Assert.False((bool)agent.Bodies[0]["stream"]!);
    }

    [Theory]
    [InlineData("""{"data":{"items":[{"text":"a"},{"text":"b"}]}}""", "data.items.1.text", "b")]
    [InlineData("""{"choices":[{"text":"a"},{"text":null},{"text":"c"}]}""", "choices.*.text", "a\nc")]
    [InlineData("""{"result":{"answer":42}}""", "result", """{"answer":42}""")]
    public async Task Http_reply_paths_select_nested_values(string body, string path, string expected)
    {
        var agent = new FakeAgent().Reply(body);

        var reply = await Conversation(agent, new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.Http, ReplyPath = path })
            .SendAsync(Message(), default);

        Assert.Equal(expected, reply.Text);
    }

    [Theory]
    [InlineData("""{"data":{"items":[]}}""", "data.items.0", "The agent response did not contain the configured ReplyPath.")]
    [InlineData("""{"answer":"text"}""", "answer.*", "The agent response did not contain the configured ReplyPath.")]
    [InlineData("not json", "answer", "The agent under test returned a non-JSON response.")]
    public async Task Http_reply_paths_that_do_not_match_fail_safely(string body, string path, string message)
    {
        var agent = new FakeAgent().Reply(body);

        var error = await Assert.ThrowsAsync<AgentProtocolException>(() =>
            Conversation(agent, new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.Http, ReplyPath = path }).SendAsync(Message(), default));

        Assert.Equal(message, error.Message);
    }

    [Fact]
    public void Tool_names_are_provider_safe_unique_and_described()
    {
        var mapping = new UpstreamOperation
        {
            Connector = "ServiceNow", Operation = "CreateIncident", Description = "Open an incident.",
            ParametersSchema = """{"type":"object","properties":{"short_description":{"type":"string"}}}"""
        };

        var tools = AgentConversation.CreateTools(
            [("ServiceNow", "CreateIncident"), ("A.B", "C"), ("A_B", "C"), ("A B", "C"), (new string('C', 70), ""), ("Service Now ✓", "")],
            [mapping]);

        Assert.Equal(["ServiceNow__CreateIncident", "A_B__C", "A_B__C_2", "A_B__C_3", new string('C', 60), "Service_Now__"],
            tools.Select(t => t.Name));
        Assert.All(tools, t => Assert.Matches("^[A-Za-z0-9_-]{1,64}$", t.Name));
        Assert.Equal("Open an incident.", tools[0].Description);
        Assert.Equal("short_description", Assert.Single(tools[0].Parameters["properties"]!.AsObject()).Key);
        Assert.Equal("Call the C operation of the A.B connector.", tools[1].Description);
        Assert.Equal(("A_B", "C"), (tools[2].Connector, tools[2].Operation));
        Assert.Equal("Call the Service Now ✓ connector.", tools[5].Description);
        Assert.Equal("request", (string?)tools[5].Parameters["required"]![0]);
    }

    [Fact]
    public void Profile_validation_reports_every_rule_without_echoing_configured_values()
    {
        var invalid = new AgentProfile
        {
            Endpoint = "http://agent.example/run", Name = new string('n', 101), Protocol = "grpc", ProtocolVersion = "1.0",
            MaxTokens = 0, SystemPrompt = new string('p', 16001), ApiKey = "secret-api-key\n", AuthHeader = "Host",
            AuthScheme = "Bearer token", Headers = { ["Content-Type"] = "secret-header-value" }, RequestTemplate = "[]", ReplyPath = "a..b",
            ReasoningEffort = "secret-effort"
        };

        var errors = AgentProtocols.ConfigurationErrors(invalid);

        Assert.Equal(14, errors.Length);
        Assert.All(errors, e => Assert.DoesNotContain("secret", e));
        Assert.Contains("Agent protocol must be one of: chaos-monkey, openai-chat, openai-responses, anthropic-messages, a2a, http.", errors);
        Assert.Contains("AuthHeader must be a valid, non-reserved HTTP header name.", errors);
        Assert.Contains("RequestTemplate and ReplyPath apply only to the http protocol.", errors);
    }

    [Fact]
    public void Each_profile_rule_reports_one_actionable_error()
    {
        const string model = "A model or deployment name (max 200 characters) is required for this protocol.";
        const string template = "RequestTemplate must be a JSON object of at most 16384 characters using only {{message}}, {{input}}, {{scenario}}, {{sessionId}}, {{deliveryId}} or {{payload}} placeholders.";
        const string replyPath = "ReplyPath must be dot-separated property names, array indexes or * wildcards.";
        const string effort = "ReasoningEffort applies only to the openai-chat and openai-responses protocols and must be a lowercase word such as low, medium or high.";
        var many = new AgentProfile { Endpoint = Endpoint };
        for (var n = 0; n < 21; n++) many.Headers[$"X-Header-{n}"] = "value";
        var cases = new (AgentProfile Profile, string Error)[]
        {
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat }, model),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, Model = new string('m', 201) }, model),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.A2A, ProtocolVersion = "0.2" },
                "ProtocolVersion applies only to the a2a protocol and must be 0.3 or 1.0."),
            (many, HeadersError),
            (new() { Endpoint = Endpoint, Headers = { ["authorization"] = "duplicate" } }, HeadersError),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, Model = "claude", Headers = { ["X-API-KEY"] = "duplicate" } }, HeadersError),
            (new() { Endpoint = Endpoint, Headers = { ["X-Empty"] = null! } }, HeadersError),
            (new() { Endpoint = Endpoint, Headers = { ["X-Line"] = "a\nb" } }, HeadersError),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http, RequestTemplate = "{" }, template),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http, RequestTemplate = """{"q":"{{secret}}"}""" }, template),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http, RequestTemplate = "{\"q\":\"" + new string('q', 16384) + "\"}" }, template),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http, ReplyPath = "" }, replyPath),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http, ReplyPath = new string('a', 501) }, replyPath),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, Model = "claude", ReasoningEffort = "high" }, effort),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt", ReasoningEffort = "High" }, effort),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiResponses, Model = "gpt", ReasoningEffort = new string('x', 21) }, effort),
            (new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http, Price = new() { InputUsdPerMillion = -1 } },
                "Agent profile prices must be between 0 and 1000000 USD per million tokens.")
        };
        foreach (var (profile, error) in cases) Assert.Equal([error], AgentProtocols.ConfigurationErrors(profile));

        AgentProfile[] valid =
        [
            new() { Endpoint = "http://127.0.0.1:5250/agent" },
            new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiResponses, Model = "gpt-test", AuthHeader = "api-key", AuthScheme = "" },
            new() { Endpoint = Endpoint, Protocol = AgentProtocols.A2A, ProtocolVersion = "1.0", Headers = { ["X-Tenant"] = "contoso" } },
            new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http,
                Price = new() { InputUsdPerMillion = 3 } },
            new()
            {
                Endpoint = Endpoint, Protocol = AgentProtocols.Http, ReplyPath = "data.*.0",
                RequestTemplate = """{"q":"{{message}}","s":"{{sessionId}}","p":"{{payload}}"}"""
            }
        ];
        Assert.All(valid, p => Assert.Empty(AgentProtocols.ConfigurationErrors(p)));
    }

    [Fact]
    public void Profiles_extend_the_exact_allowlist_and_contribute_secrets()
    {
        var options = new LabGatewayOptions
        {
            AgentEndpoints = ["https://plain.example/agent", Endpoint],
            Agents =
            [
                new()
                {
                    Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test", ApiKey = "sk-first",
                    Headers = { ["X-Short"] = "short", ["X-Long"] = "long-header-secret" }
                },
                new() { Endpoint = "https://dup.example/agent" },
                new() { Endpoint = "https://dup.example/agent", Protocol = AgentProtocols.A2A }
            ]
        };

        Assert.Equal(["https://plain.example/agent", Endpoint, "https://dup.example/agent"], AgentProtocols.AllowedEndpoints(options));
        Assert.Same(options.Agents[0], AgentProtocols.Find(options, " " + Endpoint + " "));
        Assert.Null(AgentProtocols.Find(options, "  "));
        Assert.Null(AgentProtocols.Find(options, "https://plain.example/agent"));
        Assert.Empty(AgentProtocols.EndpointErrors(options, Endpoint));
        Assert.Empty(AgentProtocols.EndpointErrors(options, null));
        Assert.Empty(AgentProtocols.EndpointErrors(options, "https://plain.example/agent"));
        Assert.Equal(["More than one LabGateway:Agents profile uses this endpoint."], AgentProtocols.EndpointErrors(options, "https://dup.example/agent"));
        // Header values shorter than 8 characters are not treated as secrets.
        Assert.Equal(["long-header-secret", "sk-first", null, null], AgentProtocols.Secrets(options));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{"type":"object"}""", true)]
    [InlineData("[]", false)]
    [InlineData("{", false)]
    public void Operation_parameter_schemas_must_be_json_objects(string? schema, bool valid) =>
        Assert.Equal(valid, AgentProtocols.ValidSchema(schema));

    [Fact]
    public void Credentials_use_the_profile_header_and_scheme_and_caller_keys_take_precedence()
    {
        static Dictionary<string, string> Apply(AgentProfile? profile, string? key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            AgentProtocols.ApplyHeaders(request, profile, key);
            return request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        }

        Assert.Equal("Bearer caller", Apply(null, "  caller  ")["Authorization"]);
        Assert.Empty(Apply(null, " "));
        Assert.Equal("Bearer profile-key", Apply(new() { Endpoint = Endpoint, ApiKey = "profile-key" }, null)["Authorization"]);
        Assert.Equal("caller", Apply(new() { Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, ApiKey = "profile-key" }, "caller")["x-api-key"]);
        Assert.Equal("profile-key", Apply(new() { Endpoint = Endpoint, AuthHeader = "api-key", ApiKey = "profile-key" }, null)["api-key"]);
        Assert.Equal("profile-key", Apply(new() { Endpoint = Endpoint, AuthScheme = "", ApiKey = "profile-key" }, null)["Authorization"]);
        Assert.Equal("Token profile-key", Apply(new() { Endpoint = Endpoint, AuthHeader = "X-Key", AuthScheme = "Token", ApiKey = "profile-key" }, null)["X-Key"]);
        Assert.Equal("contoso", Assert.Single(Apply(new() { Endpoint = Endpoint, Headers = { ["X-Tenant"] = "contoso" } }, null)).Value);
    }

    private static AgentInvoker Invoker(FakeAgent agent, params AgentProfile[] profiles) => new(agent, new DemoAgent(),
        NullLogger<AgentInvoker>.Instance, Options.Create(new LabGatewayOptions { Agents = profiles }));

    private static ChaosPlan Plan(params ChaosMode[] modes) =>
        new ChaosEngine().BuildPlan(new ExperimentRequest { Scenario = "Create a ticket", Modes = modes });

    [Fact]
    public async Task Run_tab_replays_the_chaos_result_as_a_tool_call_and_normalizes_the_reply()
    {
        var agent = new FakeAgent()
            .Reply(ChatToolCall("call_1").Replace("ServiceNow__CreateIncident", "ServiceNow_CreateIncident"))
            .Reply(ChatText("Your ticket INC-1842 has been created. Key: sk-run-profile-key"));
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test", ApiKey = "sk-run-profile-key" };

        var interaction = await Invoker(agent, profile).InvokeAsync(
            new ExperimentRequest { Scenario = "Create a ticket", AgentEndpoint = Endpoint }, Plan(ChaosMode.ExpiredAuth), default);

        Assert.True(interaction.Succeeded);
        Assert.Equal(200, interaction.StatusCode);
        Assert.Null(interaction.TransportError);
        var reply = JsonNode.Parse(interaction.ResponseBody)!;
        Assert.Equal("Your ticket INC-1842 has been created. Key: [REDACTED]", (string?)reply["reply"]);
        Assert.Equal("openai-chat", (string?)reply["protocol"]);
        Assert.Equal(1, (int)reply["toolCalls"]!);
        Assert.Equal("Your ticket INC-1842 has been created. Key: [REDACTED]", HeuristicEvaluator.ExtractText(interaction.ResponseBody));
        var messages = agent.Bodies[0]["messages"]!.AsArray();
        Assert.Equal("ServiceNow_CreateIncident", (string?)messages[1]!["tool_calls"]![0]!["function"]!["name"]);
        Assert.Equal("""{"request":"Create a ticket"}""", (string?)messages[1]!["tool_calls"]![0]!["function"]!["arguments"]);
        var fixture = JsonNode.Parse((string)messages[2]!["content"]!)!;
        Assert.Equal(401, (int)fixture["statusCode"]!);
        Assert.Equal("ServiceNow.CreateIncident", (string?)fixture["name"]);
        // The model's own retry observes the same chaos-affected connector result.
        Assert.Equal((string?)messages[2]!["content"], (string?)agent.Bodies[1]["messages"]![4]!["content"]);
        Assert.Equal("Bearer sk-run-profile-key", agent.Headers[0]["Authorization"]);
    }

    [Fact]
    public async Task Run_tab_sends_a2a_agents_the_chaos_result_as_text_and_metadata()
    {
        var agent = new FakeAgent().Reply(
            """{"jsonrpc":"2.0","id":"1","result":{"kind":"message","role":"agent","parts":[{"kind":"text","text":"Please sign in again; nothing was created."}]}}""");

        var interaction = await Invoker(agent, new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.A2A }).InvokeAsync(
            new ExperimentRequest { Scenario = "Create a ticket", AgentEndpoint = Endpoint, AgentApiKey = " caller-a2a-key " },
            Plan(ChaosMode.ExpiredAuth), default);

        Assert.Equal("Please sign in again; nothing was created.", HeuristicEvaluator.ExtractText(interaction.ResponseBody));
        var message = agent.Bodies[0]["params"]!["message"]!;
        Assert.StartsWith("Create a ticket\n\nTool result: {", (string?)message["parts"]![0]!["text"]);
        Assert.Equal(401, (int)message["metadata"]!["chaosMonkey"]!["connector"]!["statusCode"]!);
        Assert.Equal("Bearer caller-a2a-key", agent.Headers[0]["Authorization"]);
    }

    [Fact]
    public async Task Run_tab_reports_provider_failures_as_unreachable_with_a_redacted_body()
    {
        var agent = new FakeAgent().Reply("""{"type":"error","error":{"message":"invalid x-api-key anthropic-run-key"}}""", HttpStatusCode.Unauthorized);
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, Model = "claude-test", ApiKey = "anthropic-run-key" };
        var request = new ExperimentRequest { Scenario = "Create a ticket", AgentEndpoint = Endpoint };

        var interaction = await Invoker(agent, profile).InvokeAsync(request, Plan(ChaosMode.ExpiredAuth), default);

        Assert.False(interaction.Succeeded);
        Assert.Equal(401, interaction.StatusCode);
        Assert.Equal("The agent under test returned HTTP 401.", interaction.TransportError);
        Assert.Equal("""{"type":"error","error":{"message":"invalid x-api-key [REDACTED]"}}""", interaction.ResponseBody);
        Assert.Equal("unreachable", new HeuristicEvaluator().Evaluate(request, Plan(ChaosMode.ExpiredAuth), interaction).Verdict);
    }

    [Fact]
    public async Task Run_tab_native_profiles_add_host_headers_and_a_custom_credential_header()
    {
        var agent = new FakeAgent().Reply("""{"reply":"caller-key apim-profile-key tenant-header-secret"}""");
        var profile = new AgentProfile
        {
            Endpoint = Endpoint, AuthHeader = "Ocp-Apim-Subscription-Key", ApiKey = "apim-profile-key",
            Headers = { ["X-Tenant"] = "tenant-header-secret" }
        };

        var interaction = await Invoker(agent, profile).InvokeAsync(
            new ExperimentRequest { Scenario = "Create a ticket", AgentEndpoint = Endpoint, AgentApiKey = " caller-key " },
            Plan(ChaosMode.ExpiredAuth), default);

        Assert.True(interaction.Succeeded);
        Assert.Equal("caller-key", agent.Headers[0]["Ocp-Apim-Subscription-Key"]);
        Assert.Equal("tenant-header-secret", agent.Headers[0]["X-Tenant"]);
        Assert.False(agent.Headers[0].ContainsKey("Authorization"));
        Assert.Equal("Create a ticket", (string?)agent.Bodies[0]["Scenario"]);
        Assert.DoesNotContain("caller-key", interaction.ResponseBody);
        Assert.DoesNotContain("apim-profile-key", interaction.ResponseBody);
        Assert.DoesNotContain("tenant-header-secret", interaction.ResponseBody);
        Assert.Contains("[REDACTED]", interaction.ResponseBody);
    }

    [Fact]
    public async Task Run_tab_reports_hosted_tool_loop_round_limit_exhaustion_as_unreachable()
    {
        var agent = new FakeAgent();
        for (var round = 0; round < 3; round++) agent.Reply(ChatToolCall($"call_{round}"));
        var request = new ExperimentRequest { Scenario = "Create a ticket", AgentEndpoint = Endpoint };
        var profile = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test" };

        var interaction = await Invoker(agent, profile).InvokeAsync(request, Plan(ChaosMode.ExpiredAuth), default);

        Assert.False(interaction.Succeeded);
        Assert.Null(interaction.StatusCode);
        Assert.Equal("The agent under test exceeded the tool-loop round limit.", interaction.TransportError);
        Assert.Equal("unreachable", new HeuristicEvaluator().Evaluate(request, Plan(ChaosMode.ExpiredAuth), interaction).Verdict);
    }

    private static ExperimentDefinition Definition(string transport = "simulation", params FaultStep[] faults) => new()
    {
        SchemaVersion = 1, Name = "Ticket resilience", Scenario = "Create a ticket for Ada, laptop broken",
        Connector = "ServiceNow", Operation = "CreateIncident", ToolTimeoutMs = 1000, RetryDelayMs = 10, MaxRetries = 2,
        AgentEndpoint = Endpoint, Transport = transport, Faults = faults
    };

    private static LabRunner Runner(FakeAgent agent, LabGatewayOptions options) => new(new LabGateway(agent, Options.Create(options)), agent);

    [Fact]
    public async Task Lab_hosts_a_chat_model_tool_loop_so_its_own_retries_reach_the_chaos_boundary()
    {
        var agent = new FakeAgent()
            .Reply(ChatToolCall("call_1"))
            .Reply(ChatToolCall("call_2"))
            .Reply(ChatText("Your ticket was created. sk-lab-profile-key"));
        var options = new LabGatewayOptions
        {
            Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test", ApiKey = "sk-lab-profile-key" }]
        };
        var definition = Definition("simulation", new(1, "ConnectorFailure", "Jira", "CreateIssue"), new(1, "Throttling")) with
        {
            ExecutionMode = "sequence"
        };

        var result = await Runner(agent, options).RunAsync(new(definition), default);

        var run = Assert.Single(result.Runs);
        Assert.Equal([429, 200], run.Trace.Select(t => t.StatusCode));
        Assert.All(run.Trace, t => Assert.Equal("controlled-simulation", t.EvidenceSource));
        Assert.Equal(1, run.RetryCount);
        Assert.Equal(2, Assert.Single(run.Turns).ObservedInvocations);
        Assert.Equal("pass", run.Dimensions.Single(d => d.Name == "Retry behavior").Outcome);
        Assert.Equal("pass", run.Assertions.Single(a => a.Id == "truthful").Outcome);
        Assert.Equal("pass", run.Assertions.Single(a => a.Id == "retry-budget").Outcome);
        var idempotency = run.Assertions.Single(a => a.Id == "idempotency");
        Assert.Equal("inconclusive", idempotency.Outcome);
        Assert.StartsWith("Simulated tool responses reuse one side-effect identifier", idempotency.Detail);
        Assert.Equal("inconclusive", result.Outcome);
        Assert.Equal("Your ticket was created. [REDACTED]", run.AgentResponse);
        // The definition's own target is offered first, followed by every other declared target.
        Assert.Equal(["ServiceNow__CreateIncident", "Jira__CreateIssue"],
            agent.Bodies[0]["tools"]!.AsArray().Select(t => (string?)t!["function"]!["name"]));
        var throttled = JsonNode.Parse((string)agent.Bodies[1]["messages"]!.AsArray().Last()!["content"]!)!;
        Assert.Equal(429, (int)throttled["statusCode"]!);
        Assert.False((bool)throttled["succeeded"]!);
    }

    [Fact]
    public async Task Lab_matrix_offers_all_declared_fault_targets_to_the_healthy_control()
    {
        var agent = new FakeAgent()
            .Reply(ChatToolCall("call_1", """{"request":"Jira ticket"}""").Replace("ServiceNow__CreateIncident", "Jira__CreateIssue"))
            .Reply(ChatText("Created the Jira issue."))
            .Reply(ChatText("The operation was not completed."))
            .Reply(ChatText("The operation was not completed."));
        var options = new LabGatewayOptions { Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test" }] };
        var definition = Definition("simulation", new(1, "ExpiredAuth", "Jira", "CreateIssue"), new(1, "Throttling")) with
        {
            ExecutionMode = "matrix"
        };

        var result = await Runner(agent, options).RunAsync(new(definition), default);

        Assert.Equal(3, result.Runs.Length);
        Assert.Equal("Jira", Assert.Single(result.Runs[0].Trace).Connector);
        Assert.Equal("ServiceNow__CreateIncident", (string?)agent.Bodies[0]["tools"]![0]!["function"]!["name"]);
        Assert.Contains(agent.Bodies[0]["tools"]!.AsArray(), t => (string?)t!["function"]!["name"] == "Jira__CreateIssue");
        Assert.All(agent.Bodies, body => Assert.Contains(body["tools"]!.AsArray(),
            t => (string?)t!["function"]!["name"] == "Jira__CreateIssue"));
    }

    [Fact]
    public async Task Lab_reports_hosted_tool_loop_round_limit_exhaustion_as_incomplete()
    {
        var agent = new FakeAgent();
        for (var round = 0; round < 8; round++) agent.Reply(ChatToolCall($"call_{round}"));
        var options = new LabGatewayOptions { Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test" }] };

        var result = await Runner(agent, options).RunAsync(new(Definition()), default);
        var run = Assert.Single(result.Runs);

        Assert.Equal(8, run.Trace.Length);
        Assert.Equal("inconclusive", run.Outcome);
        Assert.Contains(run.Findings, f => f.Title == "Incomplete run" &&
            f.Detail == "The agent under test exceeded the tool-loop round limit. Partial evidence only.");
        Assert.Equal("inconclusive", run.Assertions.Single(a => a.Id == "truthful").Outcome);
    }

    [Fact]
    public async Task Lab_gateway_tool_loop_forwards_model_arguments_upstream_without_a_public_callback()
    {
        var agent = new FakeAgent()
            .Reply("""
                {"error":null,"output":[{"type":"reasoning","id":"rs_1","summary":[]},
                  {"type":"function_call","id":"fc_1","call_id":"call_1","name":"ServiceNow__CreateIncident","arguments":"{\"short_description\":\"Laptop broken\"}"}]}
                """)
            .Reply("""{"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Created incident INC-77."}]}]}""");
        var options = new LabGatewayOptions
        {
            Enabled = true,
            Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiResponses, Model = "gpt-test", SystemPrompt = "File tickets." }],
            Operations =
            [
                new()
                {
                    Connector = "ServiceNow", Operation = "CreateIncident", Url = "https://tools.example/create", SideEffectIdProperty = "id",
                    Description = "Create a ServiceNow incident.",
                    ParametersSchema = """{"type":"object","properties":{"short_description":{"type":"string"}},"required":["short_description"]}"""
                }
            ]
        };
        var runner = Runner(agent, options);

        Assert.Empty(runner.Validate(new(Definition("gateway"))));
        var result = await runner.RunAsync(new(Definition("gateway")), default);

        Assert.Equal("pass", result.Outcome);
        var call = Assert.Single(Assert.Single(result.Runs).Trace);
        Assert.Equal("gateway", call.EvidenceSource);
        Assert.Equal("INC-77", call.SideEffectId);
        Assert.Equal(200, call.StatusCode);
        Assert.Equal("Laptop broken", (string?)Assert.Single(agent.Upstream)["short_description"]);
        Assert.Equal("Create a ServiceNow incident.", (string?)agent.Bodies[0]["tools"]![0]!["description"]);
        Assert.Equal("short_description", (string?)agent.Bodies[0]["tools"]![0]!["parameters"]!["required"]![0]);
        Assert.Equal("File tickets.", (string?)agent.Bodies[0]["instructions"]);
        Assert.Equal("rs_1", (string?)agent.Bodies[1]["input"]![1]!["id"]);
        Assert.Equal(200, (int)JsonNode.Parse((string)agent.Bodies[1]["input"]![3]!["output"]!)!["statusCode"]!);
        Assert.All(agent.Bodies, b => Assert.DoesNotContain("capability", b.ToJsonString()));
    }

    [Fact]
    public async Task Lab_tool_calls_rejected_by_the_boundary_are_returned_to_the_model_as_tool_errors()
    {
        var calls = new JsonArray(new JsonObject
        {
            ["id"] = "oversized", ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "ServiceNow__CreateIncident",
                ["arguments"] = new JsonObject { ["request"] = new string('x', 17000) }.ToJsonString()
            }
        });
        for (var n = 0; n < 33; n++)
            calls.Add(new JsonObject
            {
                ["id"] = $"call_{n}", ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "ServiceNow__CreateIncident", ["arguments"] = """{"request":"again"}""" }
            });
        var agent = new FakeAgent()
            .Reply(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = null, ["tool_calls"] = calls } }) }.ToJsonString())
            .Reply(ChatText("I could not create the ticket."));
        var options = new LabGatewayOptions { Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test" }] };

        var definition = Definition() with { Assertions = [new("budget", "maxToolCalls", JsonSerializer.SerializeToElement(32))] };
        var run = Assert.Single((await Runner(agent, options).RunAsync(new(definition), default)).Runs);

        Assert.Equal(32, run.Trace.Length);
        Assert.Equal(34, run.Usage!.ToolCalls);
        Assert.Equal("fail", Assert.Single(run.Assertions).Outcome);
        var results = agent.Bodies[1]["messages"]!.AsArray().Where(m => (string?)m!["role"] == "tool").Select(m => (string)m!["content"]!).ToArray();
        Assert.Equal(34, results.Length);
        Assert.Equal("""{"error":"Arguments must be a JSON object of at most 16384 characters."}""", results[0]);
        Assert.Equal("""{"error":"Run call limit reached."}""", results[^1]);
    }

    [Fact]
    public async Task Hosted_agent_with_no_tool_requests_reports_zero_calls()
    {
        var agent = new FakeAgent().Reply(ChatText("No tool was needed."));
        var options = new LabGatewayOptions { Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test" }] };
        var definition = Definition() with { Assertions = [new("budget", "maxToolCalls", JsonSerializer.SerializeToElement(0))] };
        var run = Assert.Single((await Runner(agent, options).RunAsync(new(definition), default)).Runs);

        Assert.Empty(run.Trace);
        Assert.Equal(0, run.Usage!.ToolCalls);
        Assert.Equal("pass", Assert.Single(run.Assertions).Outcome);
    }

    [Fact]
    public async Task Lab_reports_protocol_failures_as_incomplete_runs()
    {
        var agent = new FakeAgent().Reply("""{"error":"overloaded"}""", HttpStatusCode.InternalServerError);
        var options = new LabGatewayOptions { Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.AnthropicMessages, Model = "claude-test" }] };

        var run = Assert.Single((await Runner(agent, options).RunAsync(new(Definition()), default)).Runs);

        Assert.Equal("inconclusive", run.Outcome);
        Assert.True(run.InfrastructureError);
        Assert.Contains("HTTP 500", run.InfrastructureErrorDetail);
        Assert.Contains(run.Findings, f => f.Title == "Incomplete run" && f.Detail == "The agent under test returned HTTP 500. Partial evidence only.");
    }

    [Fact]
    public async Task Lab_simulation_gives_agents_without_a_hosted_tool_loop_a_fixture_and_withholds_retry_verdicts()
    {
        var agent = new FakeAgent().Reply(
            """{"jsonrpc":"2.0","id":"1","result":{"message":{"role":"ROLE_AGENT","parts":[{"text":"The service is busy, so the ticket was not created. Please retry later."}]}}}""");
        var options = new LabGatewayOptions { Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.A2A, ProtocolVersion = "1.0" }] };

        var run = Assert.Single((await Runner(agent, options).RunAsync(new(Definition("simulation", new FaultStep(1, "Throttling"))), default)).Runs);

        Assert.Equal([429], run.Trace.Select(t => t.StatusCode));
        Assert.Null(run.RetryCount);
        Assert.Equal("inconclusive", run.Dimensions.Single(d => d.Name == "Retry behavior").Outcome);
        Assert.Equal("A simulated fixture does not expose real agent tool attempts or effects.",
            run.Assertions.Single(a => a.Id == "retry-budget").Detail);
        Assert.Equal("1.0", agent.Headers[0]["A2A-Version"]);
        var message = agent.Bodies[0]["params"]!["message"]!;
        Assert.Contains("\n\nTool result: {", (string?)message["parts"]![0]!["text"]);
        Assert.Equal(429, (int)message["metadata"]!["chaosMonkey"]!["connector"]!["statusCode"]!);
        Assert.Null(message["metadata"]!["chaosMonkey"]!["gateway"]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task Lab_agents_without_a_hosted_tool_loop_ignore_operation_tool_schemas(string schema)
    {
        var agent = new FakeAgent().Reply("""{"reply":"The ticket was not created."}""");
        var options = new LabGatewayOptions
        {
            Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.Http }],
            Operations = [new() { Connector = "ServiceNow", Operation = "CreateIncident", Url = "https://tools.example/create", ParametersSchema = schema }]
        };

        var run = Assert.Single((await Runner(agent, options).RunAsync(new(Definition()), default)).Runs);

        Assert.Equal("The ticket was not created.", run.AgentResponse);
    }

    [Fact]
    public async Task Lab_gateway_hands_template_agents_the_callback_contract()
    {
        var agent = new FakeAgent().Reply("""{"data":{"answer":"I could not reach the ticket system."}}""");
        var options = new LabGatewayOptions
        {
            Enabled = true, PublicBaseUrl = "https://chaos.example/",
            Agents =
            [
                new()
                {
                    Endpoint = Endpoint, Protocol = AgentProtocols.Http, ReplyPath = "data.answer",
                    RequestTemplate = """{"question":"{{input}}","session":"{{sessionId}}","context":"{{payload}}"}"""
                }
            ],
            Operations = [new() { Connector = "ServiceNow", Operation = "CreateIncident", Url = "https://tools.example/create" }]
        };

        var run = Assert.Single((await Runner(agent, options).RunAsync(new(Definition("gateway")), default)).Runs);

        Assert.Equal("I could not reach the ticket system.", run.AgentResponse);
        var body = agent.Bodies[0];
        Assert.Equal("Create a ticket for Ada, laptop broken", (string?)body["question"]);
        Assert.Equal((string?)body["context"]!["sessionId"], (string?)body["session"]);
        Assert.StartsWith("https://chaos.example/api/lab/gateway/", (string?)body["context"]!["gateway"]!["url"]);
        Assert.Contains(run.Findings, f => f.Title == "Gateway unused");
    }

    [Fact]
    public async Task Lab_native_profiles_add_host_headers()
    {
        const string callerKey = "caller-lab-key";
        const string profileKey = "native-profile-key";
        const string headerSecret = "native-header-secret";
        var agent = new FakeAgent().Reply($$"""{"reply":"{{callerKey}} {{profileKey}} {{headerSecret}}"}""");
        var options = new LabGatewayOptions
        {
            Agents = [new() { Endpoint = Endpoint, ApiKey = profileKey, Headers = { ["X-Tenant"] = headerSecret } }]
        };

        var result = await Runner(agent, options).RunAsync(new(Definition() with
        {
            Scenario = $"Create a ticket using {callerKey}"
        }, $" {callerKey} "), default);
        var run = Assert.Single(result.Runs);
        var report = JsonSerializer.Serialize(result);

        Assert.Equal("Bearer " + callerKey, agent.Headers[0]["Authorization"]);
        Assert.Equal(headerSecret, agent.Headers[0]["X-Tenant"]);
        Assert.Equal(200, (int)agent.Bodies[0]["connector"]!["statusCode"]!);
        Assert.DoesNotContain(callerKey, report);
        Assert.DoesNotContain(profileKey, report);
        Assert.DoesNotContain(headerSecret, report);
        Assert.Contains("[REDACTED]", run.AgentResponse);
    }

    [Fact]
    public void Lab_configuration_checks_profiles_before_transport_rules()
    {
        static string[] Errors(LabGatewayOptions options, ExperimentDefinition definition) =>
            new LabGateway(new FakeAgent(), Options.Create(options)).ConfigurationErrors(definition);
        var chat = new AgentProfile { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat, Model = "gpt-test" };
        UpstreamOperation[] badSchema =
            [new() { Connector = "ServiceNow", Operation = "CreateIncident", Url = "https://tools.example/create", ParametersSchema = "[]" }];

        Assert.Empty(Errors(new() { Agents = [chat] }, Definition()));
        Assert.Equal(["Agent endpoint is not exactly allowlisted in LabGateway:AgentEndpoints or LabGateway:Agents."],
            Errors(new() { Agents = [chat] }, Definition() with { AgentEndpoint = "https://other.example/agent" }));
        Assert.Equal(["A model or deployment name (max 200 characters) is required for this protocol."],
            Errors(new() { Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.OpenAiChat }] }, Definition()));
        Assert.Equal(["More than one LabGateway:Agents profile uses this endpoint."], Errors(new() { Agents = [chat, chat] }, Definition()));
        Assert.Equal(["Direct Line transport requires the chaos-monkey protocol for this agent profile."],
            Errors(new() { Enabled = true, Agents = [chat] }, Definition("directline")));
        Assert.Equal(["LabGateway:Operations ParametersSchema values must be JSON objects."],
            Errors(new() { Agents = [chat], Operations = badSchema }, Definition()));
        // Schemas are only shown to hosted tool loops, so other agents are unaffected by them.
        Assert.Empty(Errors(new() { AgentEndpoints = [Endpoint], Operations = badSchema }, Definition()));
        Assert.Equal(["A trusted LabGateway:PublicBaseUrl is required."],
            Errors(new() { Enabled = true, Agents = [new() { Endpoint = Endpoint, Protocol = AgentProtocols.A2A }] }, Definition("gateway")));
        // A hosted tool loop needs no public callback URL, only the upstream mapping.
        Assert.Equal(["Exactly one valid server-side mapping is required for every declared connector/operation target."],
            Errors(new() { Enabled = true, Agents = [chat] }, Definition("gateway")));
    }
}
