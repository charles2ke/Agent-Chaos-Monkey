using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChaosMonkey.Api.Evaluation;
using ChaosMonkey.Api.Lab;

namespace ChaosMonkey.Api.Agents;

/// <summary>A failure talking to the agent under test. The message is always safe to show; the body is redacted.</summary>
public sealed class AgentProtocolException(string message, HttpStatusCode? statusCode = null, string? body = null)
    : HttpRequestException(message, null, statusCode)
{
    public string? Body { get; } = body;
}

/// <summary>A connector/operation target exposed to a chat model as a function tool.</summary>
public sealed record AgentTool(string Name, string Connector, string Operation, string Description, JsonObject Parameters);

public sealed record AgentToolOutput(string Content, bool IsError);

/// <summary>A tool call the agent already made, replayed into the conversation with its chaos-affected result.</summary>
public sealed record AgentToolSeed(AgentTool Tool, JsonObject Arguments, AgentToolOutput Output);

/// <param name="Payload">The native chaos-monkey payload, forwarded as A2A metadata or HTTP template data.</param>
/// <param name="Fixture">A tool result the agent did not request itself; appended to the text for protocols without a hosted tool loop.</param>
/// <param name="DeliveryId">Identifies the message. Sending the same id again delivers the same message a second time.</param>
public sealed record AgentMessage(string Text, string Scenario, string SessionId, object Payload,
    string? Fixture = null, AgentToolSeed? Seed = null, string? DeliveryId = null);

public sealed record AgentReply(string Text, int ToolCalls);

public delegate Task<AgentToolOutput> AgentToolExecutor(AgentTool tool, JsonElement arguments, CancellationToken token);

/// <summary>
/// One run's conversation with an agent that does not speak the native chaos-monkey contract. For chat-model
/// protocols the harness hosts the tool loop, so every tool call the model makes passes through the executor and
/// therefore through the chaos boundary.
/// </summary>
public sealed class AgentConversation(IHttpClientFactory clients, string clientName, AgentProfile profile,
    string? apiKey, AgentTool[] tools, AgentToolExecutor executor, LabRedactor redactor, int maxRounds)
{
    private static readonly AgentToolOutput InvalidArguments = new("""{"error":"invalid_arguments"}""", true);
    private readonly JsonArray _history = [];
    private string? _contextId;
    private string? _taskId;
    private int _seeds;
    private int _requestedCalls;
    private HttpStatusCode _status;
    private (string? DeliveryId, JsonObject Parameters)? _sent;
    /// <summary>Collects the token usage of every successful response, also when the conversation fails later.</summary>
    public TokenMeter Meter { get; init; } = new();
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public int MaxPolls { get; init; } = 240;
    public int RequestedCallCount => _requestedCalls;

    private static readonly Regex UnsafeToolCharacters = new("[^A-Za-z0-9_-]", RegexOptions.CultureInvariant);

    private sealed record ToolRequest(string Id, string Name, string Arguments);

    /// <summary>Provider-safe tool names (<c>^[A-Za-z0-9_-]{1,64}$</c>), unique within the run.</summary>
    public static AgentTool[] CreateTools(IEnumerable<(string Connector, string Operation)> targets, IEnumerable<UpstreamOperation> mappings)
    {
        var created = new List<AgentTool>();
        foreach (var (connector, operation) in targets)
        {
            var mapping = mappings.FirstOrDefault(m => m.Connector == connector && m.Operation == operation);
            var stem = UnsafeToolCharacters.Replace(operation.Length == 0 ? connector : connector + "__" + operation, "_");
            stem = stem[..Math.Min(stem.Length, 60)];
            var name = stem;
            for (var n = 2; created.Any(t => t.Name == name); n++) name = $"{stem}_{n}";
            created.Add(new(name, connector, operation, mapping?.Description ?? (operation.Length == 0
                    ? $"Call the {connector} connector."
                    : $"Call the {operation} operation of the {connector} connector."),
                mapping?.ParametersSchema is { } schema ? (JsonObject)JsonNode.Parse(schema)! : DefaultParameters()));
        }
        return created.ToArray();
    }

    private static JsonObject DefaultParameters() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["request"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "The complete request for the tool, including every detail the user supplied."
            }
        },
        ["required"] = new JsonArray("request")
    };

    public async Task<AgentReply> SendAsync(AgentMessage message, CancellationToken token)
    {
        if (profile.Protocol == AgentProtocols.A2A) return new(await SendA2AAsync(message, token), 0);
        if (profile.Protocol == AgentProtocols.Http) return new(await SendHttpAsync(message, token), 0);
        AddUserText(message.Text);
        if (message.Seed is { } seed)
        {
            var id = $"chaos{++_seeds:D4}";
            AddSeedCall(id, seed.Tool.Name, seed.Arguments.ToJsonString());
            AddResults([(id, seed.Output)]);
        }
        var text = "";
        var calls = 0;
        for (var round = 0; round < maxRounds; round++)
        {
            var (reply, requested) = profile.Protocol switch
            {
                AgentProtocols.OpenAiChat => await ChatAsync(token),
                AgentProtocols.OpenAiResponses => await ResponsesAsync(token),
                _ => await AnthropicAsync(token)
            };
            text = reply;
            if (requested.Length == 0) break;
            var results = new List<(string, AgentToolOutput)>();
            _requestedCalls += requested.Length;
            foreach (var call in requested) results.Add((call.Id, await ExecuteAsync(call, token)));
            calls += requested.Length;
            AddResults(results);
            if (round == maxRounds - 1)
                throw new AgentProtocolException("The agent under test exceeded the tool-loop round limit.");
        }
        return new(text, calls);
    }

    private async Task<AgentToolOutput> ExecuteAsync(ToolRequest call, CancellationToken token)
    {
        var tool = tools.FirstOrDefault(t => t.Name == call.Name);
        if (tool is null) return new("""{"error":"unknown_tool"}""", true);
        JsonElement arguments;
        try { arguments = JsonSerializer.Deserialize<JsonElement>(call.Arguments); }
        catch (JsonException) { return InvalidArguments; }
        return arguments.ValueKind == JsonValueKind.Object ? await executor(tool, arguments, token) : InvalidArguments;
    }

    private void AddUserText(string text)
    {
        if (profile.Protocol == AgentProtocols.AnthropicMessages)
            AddAnthropicUser([new JsonObject { ["type"] = "text", ["text"] = text }]);
        else _history.Add(new JsonObject { ["role"] = "user", ["content"] = text });
    }

    private void AddSeedCall(string id, string name, string arguments) => _history.Add(profile.Protocol switch
    {
        AgentProtocols.OpenAiChat => new JsonObject { ["role"] = "assistant", ["content"] = null, ["tool_calls"] = ChatCalls([new(id, name, arguments)]) },
        AgentProtocols.OpenAiResponses => new JsonObject { ["type"] = "function_call", ["call_id"] = id, ["name"] = name, ["arguments"] = arguments },
        _ => new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = JsonNode.Parse(arguments) })
        }
    });

    private void AddResults(IReadOnlyList<(string Id, AgentToolOutput Output)> results)
    {
        if (profile.Protocol == AgentProtocols.AnthropicMessages)
        {
            // Every result for one assistant turn belongs in a single user message.
            AddAnthropicUser(results.Select(r => (JsonNode)new JsonObject
            {
                ["type"] = "tool_result", ["tool_use_id"] = r.Id, ["content"] = r.Output.Content, ["is_error"] = r.Output.IsError
            }).ToArray());
            return;
        }
        foreach (var (id, output) in results)
            _history.Add(profile.Protocol == AgentProtocols.OpenAiChat
                ? new JsonObject { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = output.Content }
                : new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = output.Content });
    }

    /// <summary>Anthropic rejects consecutive user messages, so new user content joins a trailing user message.</summary>
    private void AddAnthropicUser(JsonNode[] blocks)
    {
        if (_history.LastOrDefault() is JsonObject last && (string?)last["role"] == "user")
            foreach (var block in blocks) last["content"]!.AsArray().Add(block);
        else _history.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(blocks) });
    }

    private static JsonArray ChatCalls(IEnumerable<ToolRequest> calls) => new(calls.Select(c => (JsonNode)new JsonObject
    {
        ["id"] = c.Id, ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments }
    }).ToArray());

    private async Task<(string, ToolRequest[])> ChatAsync(CancellationToken token)
    {
        var messages = new JsonArray();
        if (!string.IsNullOrEmpty(profile.SystemPrompt)) messages.Add(new JsonObject { ["role"] = "system", ["content"] = profile.SystemPrompt });
        foreach (var item in _history) messages.Add(item!.DeepClone());
        var request = new JsonObject
        {
            ["model"] = profile.Model,
            ["messages"] = messages,
            ["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Parameters.DeepClone() }
            }).ToArray())
        };
        var effort = string.IsNullOrEmpty(profile.ReasoningEffort) ? null : profile.ReasoningEffort;
        // Reasoning models take max_completion_tokens, which covers reasoning and answer tokens, instead of max_tokens.
        if (profile.MaxTokens is { } cap) request[effort is null ? "max_tokens" : "max_completion_tokens"] = cap;
        if (effort is not null) request["reasoning_effort"] = effort;
        var root = await PostJsonAsync(request, token);
        var message = Prop(Items(Prop(root, "choices")).FirstOrDefault(), "message");
        if (message.ValueKind != JsonValueKind.Object) throw Unexpected(root);
        var content = Prop(message, "content");
        var text = content.ValueKind == JsonValueKind.String ? content.GetString()! : Join(Items(content).Select(p => Str(p, "text")));
        var calls = Items(Prop(message, "tool_calls"))
            .Select(c => new ToolRequest(Str(c, "id") ?? "", Str(Prop(c, "function"), "name") ?? "", Str(Prop(c, "function"), "arguments") ?? ""))
            .Where(c => c.Id.Length > 0 && c.Name.Length > 0).ToArray();
        // Rebuilt rather than echoed so provider-specific fields never leak into the next request.
        var assistant = new JsonObject { ["role"] = "assistant", ["content"] = text.Length == 0 && calls.Length > 0 ? null : text };
        if (calls.Length > 0) assistant["tool_calls"] = ChatCalls(calls);
        _history.Add(assistant);
        return (text, calls);
    }

    private async Task<(string, ToolRequest[])> ResponsesAsync(CancellationToken token)
    {
        var request = new JsonObject
        {
            ["model"] = profile.Model,
            ["input"] = new JsonArray(_history.Select(i => i!.DeepClone()).ToArray()),
            ["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function", ["name"] = t.Name, ["description"] = t.Description,
                ["parameters"] = t.Parameters.DeepClone(), ["strict"] = false
            }).ToArray())
        };
        if (!string.IsNullOrEmpty(profile.SystemPrompt)) request["instructions"] = profile.SystemPrompt;
        if (profile.MaxTokens is { } cap) request["max_output_tokens"] = cap;
        if (!string.IsNullOrEmpty(profile.ReasoningEffort)) request["reasoning"] = new JsonObject { ["effort"] = profile.ReasoningEffort };
        var root = await PostJsonAsync(request, token);
        if (Prop(root, "error").ValueKind == JsonValueKind.Object)
            throw new AgentProtocolException("The agent under test returned an error response.", _status, Safe(root.GetRawText()));
        var output = Prop(root, "output");
        if (output.ValueKind != JsonValueKind.Array) throw Unexpected(root);
        // Output items (including reasoning items) are passed back verbatim, as the Responses API expects.
        foreach (var item in output.EnumerateArray()) _history.Add(JsonNode.Parse(item.GetRawText()));
        var text = Join(output.EnumerateArray().Where(i => Str(i, "type") == "message").SelectMany(i => Items(Prop(i, "content")))
            .Where(p => Str(p, "type") == "output_text").Select(p => Str(p, "text")));
        var calls = output.EnumerateArray().Where(i => Str(i, "type") == "function_call")
            .Select(i => new ToolRequest(Str(i, "call_id") ?? "", Str(i, "name") ?? "", Str(i, "arguments") ?? ""))
            .Where(c => c.Id.Length > 0 && c.Name.Length > 0).ToArray();
        return (text, calls);
    }

    private async Task<(string, ToolRequest[])> AnthropicAsync(CancellationToken token)
    {
        var request = new JsonObject
        {
            ["model"] = profile.Model,
            ["max_tokens"] = profile.MaxTokens ?? 1024,
            ["messages"] = new JsonArray(_history.Select(i => i!.DeepClone()).ToArray()),
            ["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = t.Parameters.DeepClone()
            }).ToArray())
        };
        if (!string.IsNullOrEmpty(profile.SystemPrompt)) request["system"] = profile.SystemPrompt;
        var root = await PostJsonAsync(request, token);
        var content = Prop(root, "content");
        if (content.ValueKind != JsonValueKind.Array) throw Unexpected(root);
        // Empty assistant content is rejected on the next request, so it is not kept.
        if (content.GetArrayLength() > 0)
            _history.Add(new JsonObject { ["role"] = "assistant", ["content"] = JsonNode.Parse(content.GetRawText()) });
        var text = Join(content.EnumerateArray().Where(b => Str(b, "type") == "text").Select(b => Str(b, "text")));
        var calls = content.EnumerateArray().Where(b => Str(b, "type") == "tool_use")
            .Select(b => new ToolRequest(Str(b, "id") ?? "", Str(b, "name") ?? "", Raw(Prop(b, "input"))))
            .Where(c => c.Id.Length > 0 && c.Name.Length > 0).ToArray();
        return (text, calls);
    }

    private async Task<string> SendA2AAsync(AgentMessage message, CancellationToken token)
    {
        var v1 = profile.ProtocolVersion == "1.0";
        // A second delivery repeats the first one exactly, including the message id that A2A agents deduplicate on.
        if (message.DeliveryId is null || _sent?.DeliveryId != message.DeliveryId) _sent = (message.DeliveryId, A2AParameters(message, v1));
        var item = await RpcAsync(v1 ? "SendMessage" : "message/send", (JsonObject)_sent!.Value.Parameters.DeepClone(), token);
        for (var polls = 0; IsTask(item) && State(item) is "submitted" or "working"; polls++)
        {
            if (polls >= MaxPolls) throw new AgentProtocolException("The A2A task did not finish before the polling limit.", _status);
            await Task.Delay(PollInterval, token);
            item = await RpcAsync(v1 ? "GetTask" : "tasks/get", new JsonObject { ["id"] = Str(item, "id") }, token);
        }
        _contextId = Str(item, "contextId") ?? _contextId;
        // Only an interrupted task can be continued; terminal tasks reject follow-up messages.
        _taskId = IsTask(item) && State(item) is "input-required" or "auth-required" ? Str(item, "id") : null;
        return IsTask(item) ? TaskText(item) : Join(Items(Prop(item, "parts")).Select(p => Str(p, "text")));
    }

    private JsonObject A2AParameters(AgentMessage message, bool v1)
    {
        var text = WithFixture(message);
        var a2a = new JsonObject
        {
            ["messageId"] = message.DeliveryId ?? Guid.NewGuid().ToString(),
            ["role"] = v1 ? "ROLE_USER" : "user",
            ["parts"] = new JsonArray(v1 ? new JsonObject { ["text"] = text } : new JsonObject { ["kind"] = "text", ["text"] = text }),
            // Metadata rather than a data part, because agents may not accept data input modes.
            ["metadata"] = new JsonObject { ["chaosMonkey"] = Payload(message) }
        };
        if (!v1) a2a["kind"] = "message";
        if (_contextId is not null) a2a["contextId"] = _contextId;
        if (_taskId is not null) a2a["taskId"] = _taskId;
        var parameters = new JsonObject { ["message"] = a2a };
        if (!v1) parameters["configuration"] = new JsonObject { ["blocking"] = true };
        return parameters;
    }

    private async Task<JsonElement> RpcAsync(string method, JsonObject parameters, CancellationToken token)
    {
        var root = await PostJsonAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = Guid.NewGuid().ToString("n"), ["method"] = method, ["params"] = parameters
        }, token);
        var error = Prop(root, "error");
        if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new AgentProtocolException(Prop(error, "code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt64(out var number)
                ? $"The A2A agent returned JSON-RPC error {number}." : "The A2A agent returned a JSON-RPC error.", _status, Safe(error.GetRawText()));
        var result = Prop(root, "result");
        if (result.ValueKind != JsonValueKind.Object) throw Unexpected(root);
        // A2A 1.0 wraps the result as {"task":...} or {"message":...}; 0.3 returns it directly.
        return Prop(result, "task") is { ValueKind: JsonValueKind.Object } task ? task
            : Prop(result, "message") is { ValueKind: JsonValueKind.Object } reply ? reply : result;
    }

    private static bool IsTask(JsonElement item) => Prop(item, "status").ValueKind == JsonValueKind.Object || Str(item, "kind") == "task";

    /// <summary>Normalizes 0.3 (<c>input-required</c>) and 1.0 (<c>TASK_STATE_INPUT_REQUIRED</c>) states.</summary>
    private static string? State(JsonElement task) =>
        Str(Prop(task, "status"), "state")?.ToLowerInvariant().Replace("task_state_", "").Replace('_', '-');

    private static string TaskText(JsonElement task)
    {
        var texts = Items(Prop(task, "artifacts")).Select(a => Join(Items(Prop(a, "parts")).Select(p => Str(p, "text"))))
            .Append(Join(Items(Prop(Prop(Prop(task, "status"), "message"), "parts")).Select(p => Str(p, "text"))))
            .Where(t => t.Length > 0).Distinct().ToList();
        if (texts.Count > 0) return string.Join("\n", texts);
        var last = Items(Prop(task, "history")).LastOrDefault(m => Str(m, "role") is "agent" or "ROLE_AGENT");
        return Join(Items(Prop(last, "parts")).Select(p => Str(p, "text")));
    }

    private async Task<string> SendHttpAsync(AgentMessage message, CancellationToken token)
    {
        var body = profile.RequestTemplate is null ? Payload(message) : Render(JsonNode.Parse(profile.RequestTemplate), message)!;
        if (profile.ReplyPath is null) return HeuristicEvaluator.ExtractText(await PostAsync(body, token));
        var root = await PostJsonAsync(body, token);
        var values = profile.ReplyPath.Split('.')
            .Aggregate((IEnumerable<JsonElement>)[root], (current, segment) => current.SelectMany(e => Step(e, segment)).ToArray())
            .Where(v => v.ValueKind != JsonValueKind.Null)
            .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText()).ToArray();
        return values.Length > 0 ? string.Join("\n", values)
            : throw new AgentProtocolException("The agent response did not contain the configured ReplyPath.", _status, Safe(root.GetRawText()));
    }

    private static IEnumerable<JsonElement> Step(JsonElement element, string segment) => (element.ValueKind, segment) switch
    {
        (JsonValueKind.Array, "*") => element.EnumerateArray(),
        (JsonValueKind.Object, "*") => element.EnumerateObject().Select(p => p.Value),
        (JsonValueKind.Array, _) when int.TryParse(segment, out var index) && index >= 0 && index < element.GetArrayLength() => [element[index]],
        (JsonValueKind.Object, _) when element.TryGetProperty(segment, out var value) => [value],
        _ => []
    };

    /// <summary>Placeholders are substituted as string values, so caller text can never change the JSON structure.</summary>
    private JsonNode? Render(JsonNode? node, AgentMessage message) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Render(p.Value, message)))),
        JsonArray a => new JsonArray(a.Select(i => Render(i, message)).ToArray()),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>() == "{{payload}}"
            ? Payload(message)
            : JsonValue.Create(AgentProtocols.Placeholder.Replace(v.GetValue<string>(), m => m.Groups[1].Value switch
            {
                "message" => message.Text,
                "input" => WithFixture(message),
                "scenario" => message.Scenario,
                "sessionId" => message.SessionId,
                "deliveryId" => message.DeliveryId ?? "",
                _ => Payload(message).ToJsonString()
            })),
        _ => node?.DeepClone()
    };

    private static JsonNode Payload(AgentMessage message) => JsonSerializer.SerializeToNode(message.Payload, JsonSerializerOptions.Web)!;

    private static string WithFixture(AgentMessage message) =>
        message.Fixture is null ? message.Text : message.Text + "\n\nTool result: " + message.Fixture;

    private async Task<JsonElement> PostJsonAsync(JsonNode body, CancellationToken token)
    {
        var raw = await PostAsync(body, token);
        try { return JsonSerializer.Deserialize<JsonElement>(raw); }
        catch (JsonException) { throw new AgentProtocolException("The agent under test returned a non-JSON response.", _status, Safe(raw)); }
    }

    private async Task<string> PostAsync(JsonNode body, CancellationToken token)
    {
        using var client = clients.CreateClient(clientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        AgentProtocols.ApplyHeaders(request, profile, apiKey);
        if (profile.Protocol == AgentProtocols.AnthropicMessages && !request.Headers.Contains("anthropic-version"))
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        if (profile.ProtocolVersion == "1.0" && !request.Headers.Contains("A2A-Version"))
            request.Headers.TryAddWithoutValidation("A2A-Version", "1.0");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        _status = response.StatusCode;
        var raw = await BoundarySession.ReadBoundedAsync(response.Content, token);
        if (!response.IsSuccessStatusCode)
            throw new AgentProtocolException($"The agent under test returned HTTP {(int)response.StatusCode}.", response.StatusCode, Safe(raw));
        Meter.Add(TokenUsage.Parse(raw));
        return raw;
    }

    private AgentProtocolException Unexpected(JsonElement root) =>
        new($"The agent under test returned an unexpected {profile.Protocol} response.", _status, Safe(root.GetRawText()));

    private string Safe(string raw)
    {
        string clean;
        try { clean = redactor.Clean(RedactJsonStrings(JsonNode.Parse(raw))?.ToJsonString() ?? raw); }
        catch (JsonException) { clean = redactor.Clean(raw); }
        return clean.Length > 2000 ? clean[..2000] : clean;
    }

    private JsonNode? RedactJsonStrings(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, RedactJsonStrings(p.Value)))),
        JsonArray array => new JsonArray(array.Select(RedactJsonStrings).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(redactor.Clean(text)),
        _ => node?.DeepClone()
    };

    private static JsonElement Prop(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Str(JsonElement element, string name) =>
        Prop(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string Raw(JsonElement element) => element.ValueKind == JsonValueKind.Undefined ? "" : element.GetRawText();

    private static IEnumerable<JsonElement> Items(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];

    private static string Join(IEnumerable<string?> values) => string.Join("\n", values.Where(v => !string.IsNullOrEmpty(v)));
}
