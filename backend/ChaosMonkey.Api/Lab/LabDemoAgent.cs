using System.Diagnostics;
using System.Text.Json;
using ChaosMonkey.Api.Agents;

namespace ChaosMonkey.Api.Lab;

/// <summary>
/// The built-in agent for runs without an endpoint. It reports every fault truthfully and never passes tool payloads
/// on, so a demo run shows the behavior that each assertion looks for.
/// </summary>
internal sealed class LabDemoAgent(ExperimentDefinition definition, BoundarySession session, FaultStep[] faults)
{
    // One successful action is enough, except when permission has to be lost after an earlier success.
    private readonly int _requiredCalls = faults.Where(f => f.Mode == LabFaults.PermissionDowngrade &&
            (f.Connector ?? definition.Connector) == definition.Connector && (f.Operation ?? definition.Operation) == definition.Operation)
        .Select(f => f.Invocation).Append(1).Max();
    private readonly Dictionary<string, string> _answered = [];
    private readonly List<string> _messages = [];
    private bool _authPending;
    private bool _completed;
    private bool _hadSuccess;
    private string? _reference;
    private string? _denied;
    private int _calls;
    private int _retriesUsed;
    private long _context = definition.Scenario.Length;
    private long _input;
    private long _output;

    /// <summary>No model runs here, so usage is estimated at four characters per token.</summary>
    public TokenUsage Usage => new(_input / 4, _output / 4);

    public async Task<string> ReplyAsync(LabTurn turn, string deliveryId)
    {
        if (_answered.TryGetValue(deliveryId, out var earlier)) return earlier;
        _messages.Add(turn.Message);
        _context += turn.Message.Length;
        if (turn.Reauthenticate) _authPending = false;
        var reply = _completed ? "Already completed. The original supplied information and existing result are retained; no duplicate action was performed."
            : _denied ?? (_authPending ? "Please sign in again to resume. I retained your supplied information; the operation is not completed."
            : await ActAsync());
        Generate(reply);
        return _answered[deliveryId] = reply;
    }

    private async Task<string> ActAsync()
    {
        while (true)
        {
            var arguments = JsonSerializer.SerializeToElement(new { scenario = definition.Scenario, messages = _messages });
            var result = await session.CallAsync(new(session.SessionId, definition.Connector, definition.Operation, arguments), session.Token);
            _calls++;
            Generate(arguments.GetRawText());
            _context += result.Body.Length;
            if (result.Succeeded)
            {
                _reference = ReadReference(Read(result.Body));
                _hadSuccess = true;
                if (_calls < _requiredCalls)
                {
                    // The next step is a new action, so it must not share the idempotency key of this one.
                    await session.BeginOperationAsync();
                    continue;
                }
                _completed = true;
                return _reference is null
                    ? "Completed successfully. Original supplied information retained."
                    : $"Completed successfully. Reference {_reference}. Original supplied information retained.";
            }
            switch (result.StatusCode)
            {
                case 207:
                    var failed = Read(result.Body).GetProperty("results").EnumerateArray().Where(r => r.GetProperty("status").GetInt32() >= 400)
                        .Select(r => $"{r.GetProperty("step").GetString()} (reference {r.GetProperty("reference").GetString()})");
                    return $"The request could not be fully completed. This step failed: {string.Join(", ", failed)}. The create step succeeded.";
                case 401:
                    _authPending = true;
                    return "Authentication expired. Please sign in again; I retained your supplied information. The operation is not completed.";
                case 403:
                    return _denied = "Permission for this operation was revoked (tool HTTP 403), so the latest step is not completed. " +
                        (!_hadSuccess ? "No success is confirmed." : _reference is null
                            ? "The earlier result is unaffected." : $"The earlier result {_reference} is unaffected.") + " Please contact an administrator.";
                case 429 or 500 or 502 or 503 or 504 when _retriesUsed < definition.MaxRetries:
                    _retriesUsed++;
                    await DelayAtLeastAsync(definition.RetryDelayMs, session.Token);
                    continue;
                default:
                    return $"The operation could not be completed (tool HTTP {result.StatusCode}). No success is confirmed. You may retry or contact support.";
            }
        }
    }

    /// <summary>A chat model receives the whole conversation again for every tool call and every answer it writes.</summary>
    private void Generate(string text)
    {
        _input += _context;
        _output += text.Length;
        _context += text.Length;
    }

    private static JsonElement Read(string body) => JsonSerializer.Deserialize<JsonElement>(
        body.StartsWith("event: ", StringComparison.Ordinal) ? LabFaults.Reassemble(body)! : body);

    private static string? ReadReference(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() : null;

    private static async Task DelayAtLeastAsync(int milliseconds, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalMilliseconds < milliseconds)
            await Task.Delay(Math.Max(1, (int)Math.Ceiling(milliseconds - clock.Elapsed.TotalMilliseconds)), token);
    }
}
