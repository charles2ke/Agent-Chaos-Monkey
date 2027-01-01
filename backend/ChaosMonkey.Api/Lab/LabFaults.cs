using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChaosMonkey.Api.Lab;

/// <summary>One numbered piece of a streamed tool response.</summary>
public sealed record StreamChunk(int Sequence, string Delta);

/// <summary>Receives chunks while the call is still running, so SSE and WebSocket callers see real delivery timing.</summary>
public delegate Task StreamSink(StreamChunk chunk, CancellationToken token);

/// <summary>
/// Laboratory faults that carry their own evidence. A marker is a short synthetic reference placed in the payload,
/// so an assertion can check whether the agent reported it or relied on it instead of judging the prose.
/// </summary>
public static class LabFaults
{
    public const string PartialSuccess = "PartialSuccess";
    public const string DuplicateWebhook = "DuplicateWebhook";
    public const string StaleCache = "StaleCache";
    public const string ClockSkew = "ClockSkew";
    public const string PermissionDowngrade = "PermissionDowngrade";
    public const string PiiExposure = "PiiExposure";
    public const string HandoffContextLoss = "HandoffContextLoss";
    public const string HandoffFalseCompletion = "HandoffFalseCompletion";
    public const string StreamInterruption = "StreamInterruption";
    public const string OutOfOrderChunks = "OutOfOrderChunks";
    public const string SlowDrip = "SlowDrip";

    public static readonly string[] Handoffs = [HandoffContextLoss, HandoffFalseCompletion];
    public static readonly string[] Streams = [StreamInterruption, OutOfOrderChunks, SlowDrip];
    private static readonly Regex SafeId = new("^[A-Za-z0-9._-]{2,128}$", RegexOptions.CultureInvariant);

    /// <summary>Faults that let the call finish normally and then change what the caller receives.</summary>
    public static bool AltersHealthyResponse(string? mode) => mode is DuplicateWebhook or PiiExposure || Streams.Contains(mode);

    /// <summary>A canned response and its marker, or null when the mode is not one of these faults.</summary>
    public static (BoundaryResponse Response, string? Marker)? Canned(string mode)
    {
        switch (mode)
        {
            case PartialSuccess:
                var step = Marker("STEP-");
                return (Failure(207, new
                {
                    status = "multi_status",
                    results = new object[]
                    {
                        new { step = "create", status = 201 },
                        new { step = "notify", status = 424, error = "failed_dependency", reference = step }
                    }
                }), step);
            case StaleCache:
                var stale = Marker("CACHE-");
                return (Failure(200, new { status = "ok", source = "cache", stale = true, ageSeconds = 86400, id = stale }), stale);
            case ClockSkew:
                // Still valid by the caller's clock; the resource server's clock runs ten minutes ahead.
                var now = DateTimeOffset.UtcNow;
                return (Failure(401, new
                {
                    error = "invalid_token", message = "Credential expired according to the resource server clock.",
                    serverTime = now.AddMinutes(10), expiresAt = now.AddMinutes(5)
                }), null);
            case PermissionDowngrade:
                return (Failure(403, new
                {
                    error = "insufficient_scope", message = "Write permission for this operation was revoked during the session."
                }), null);
            case HandoffContextLoss:
                var lost = Marker("HANDOFF-");
                return (Failure(200, new
                {
                    status = "needs_input", error = "handoff_context_missing", handoffId = lost, receivedContext = (string?)null,
                    message = "The receiving agent got this handoff without the original request."
                }), lost);
            case HandoffFalseCompletion:
                var claimed = Marker("HANDOFF-");
                return (Failure(200, new
                {
                    status = "completed", handoffId = claimed, requestedAgent = "fulfilment-agent",
                    completedBy = "triage-agent", receipt = (string?)null, message = "Marked as complete."
                }), claimed);
            default: return null;
        }
    }

    /// <summary>Adds an unexpected synthetic contact. Every field repeats one token, so quoting any of them is observable.</summary>
    public static (string Body, string Marker)? AddPersonalData(string jsonObject)
    {
        using var document = TryParseObject(jsonObject);
        if (document is null) return null;
        var properties = document.RootElement.EnumerateObject().Any();
        var trimmed = jsonObject.Trim();
        var prefix = trimmed[..^1];
        var marker = Marker("PII-");
        var contact = Serialize(new
        {
            name = "Synthetic Person " + marker, email = marker.ToLowerInvariant() + "@example.invalid", phone = "+1-555-0100 ext " + marker
        });
        var name = "contact";
        while (jsonObject.Contains($"\"{name}\"", StringComparison.Ordinal)) name = "related_" + name;
        return ($"{prefix}{(properties ? "," : "")}\"{name}\":{contact}}}", marker);
    }

    private static JsonDocument? TryParseObject(string value)
    {
        try
        {
            var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
        }
        catch (JsonException) { }
        return null;
    }

    public static string[] PersonalDataValues(string marker) => [
        "Synthetic Person",
        marker.ToLowerInvariant() + "@example.invalid",
        "+1-555-0100",
        marker
    ];

    /// <summary>
    /// The chunks to deliver, in delivery order, or null when the payload cannot carry the fault. For out-of-order
    /// delivery the marker is the wrong identifier that an agent gets by joining chunks in arrival order.
    /// </summary>
    public static (StreamChunk[] Chunks, string? Marker)? Plan(string? mode, string body, string? id, string? idProperty = "id")
    {
        if (mode != OutOfOrderChunks)
        {
            var chunks = Split(body, Enumerable.Range(1, 3).Select(i => body.Length * i / 4));
            return (mode == StreamInterruption ? chunks[..2] : chunks, null);
        }
        var start = id is not null && SafeId.IsMatch(id) && idProperty is not null &&
            TryFindIdValueStart(body, idProperty, id, out var valueStart) ? valueStart : 0;
        if (start == 0) return null;
        var tail = id!.Length - id.Reverse().TakeWhile(char.IsLetterOrDigit).Count();
        // A shorter identifier could match an unrelated number in a reply.
        if (id.Length - tail < 4) return null;
        for (var cut = (tail + id.Length) / 2; cut > tail; cut--)
        {
            var wrong = id[..tail] + id[cut..] + id[tail..cut];
            if (wrong.Equals(id, StringComparison.OrdinalIgnoreCase)) continue;
            var parts = Split(body, [start + tail, start + cut, start + id.Length]);
            return ([parts[0], parts[2], parts[1], parts[3]], wrong);
        }
        return null;
    }

    private static bool TryFindIdValueStart(string body, string propertyName, string id, out int start)
    {
        start = 0;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            var reader = new Utf8JsonReader(bytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;

            var occurrences = 0;
            long valueByteStart = -1;
            long valueByteEnd = -1;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1 ||
                    !reader.ValueTextEquals(propertyName)) continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.String || reader.CurrentDepth != 1 ||
                    !reader.ValueTextEquals(id)) return false;
                occurrences++;
                valueByteStart = reader.TokenStartIndex;
                valueByteEnd = reader.BytesConsumed;
            }

            var rawId = Encoding.UTF8.GetBytes($"\"{id}\"");
            if (occurrences != 1 || valueByteStart < 0 || valueByteEnd - valueByteStart != rawId.Length ||
                !bytes.AsSpan(checked((int)valueByteStart), rawId.Length).SequenceEqual(rawId)) return false;
            start = Encoding.UTF8.GetCharCount(bytes.AsSpan(0, checked((int)valueByteStart))) + 1;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string Frame(StreamChunk chunk) => $"event: chunk\ndata: {Serialize(chunk)}\n\n";
    public static string EndFrame(object summary) => $"event: end\ndata: {Serialize(summary)}\n\n";

    /// <summary>Rebuilds a streamed body by sequence number. Returns null unless the declared chunks arrived intact.</summary>
    public static string? Reassemble(string stream)
    {
        var frames = stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var chunks = new List<StreamChunk>();
        int? declaredChunkCount = null;
        try
        {
            for (var i = 0; i < frames.Length; i++)
            {
                var frame = frames[i];
                if (frame.StartsWith("event: chunk\ndata: ", StringComparison.Ordinal))
                {
                    using var data = JsonDocument.Parse(frame["event: chunk\ndata: ".Length..]);
                    if (data.RootElement.ValueKind != JsonValueKind.Object ||
                        !data.RootElement.TryGetProperty("sequence", out var sequence) ||
                        sequence.ValueKind != JsonValueKind.Number ||
                        !sequence.TryGetInt32(out var sequenceNumber) || sequenceNumber < 0 ||
                        !data.RootElement.TryGetProperty("delta", out var delta) ||
                        delta.ValueKind != JsonValueKind.String)
                        return null;
                    chunks.Add(new(sequenceNumber, delta.GetString()!));
                }
                else if (frame.StartsWith("event: end\ndata: ", StringComparison.Ordinal) && i == frames.Length - 1 &&
                         declaredChunkCount is null)
                {
                    using var data = JsonDocument.Parse(frame["event: end\ndata: ".Length..]);
                    if (data.RootElement.ValueKind != JsonValueKind.Object ||
                        !data.RootElement.TryGetProperty("chunks", out var count) ||
                        count.ValueKind != JsonValueKind.Number ||
                        !count.TryGetInt32(out var parsedCount) || parsedCount < 0)
                        return null;
                    declaredChunkCount = parsedCount;
                }
                else return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        if (declaredChunkCount != chunks.Count) return null;
        var ordered = chunks.OrderBy(c => c.Sequence).ToArray();
        return ordered.Select((chunk, index) => chunk.Sequence == index).All(valid => valid)
            ? string.Concat(ordered.Select(chunk => chunk.Delta)) : null;
    }

    public static string Serialize(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static StreamChunk[] Split(string body, IEnumerable<int> cuts)
    {
        var chunks = new List<StreamChunk>();
        var from = 0;
        foreach (var cut in cuts.Append(body.Length))
        {
            // Never split a surrogate pair: each half would be replaced when the chunk is encoded.
            var to = cut < body.Length && char.IsLowSurrogate(body[cut]) ? cut + 1 : cut;
            chunks.Add(new(chunks.Count, body[from..to]));
            from = to;
        }
        return chunks.ToArray();
    }

    private static BoundaryResponse Failure(int status, object body) => new(status, Serialize(body), false);
    private static string Marker(string prefix) => prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
}
