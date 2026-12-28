using System.Text.Json;

namespace ChaosMonkey.Api.Agents;

/// <summary>Host-configured price used to estimate spend. Without one, cost is reported as unknown rather than guessed.</summary>
public sealed class TokenPrice
{
    public decimal InputUsdPerMillion { get; set; }
    public decimal OutputUsdPerMillion { get; set; }
    public bool IsValid => InputUsdPerMillion is >= 0 and <= 1_000_000 && OutputUsdPerMillion is >= 0 and <= 1_000_000;
    public decimal Estimate(TokenUsage usage) =>
        (usage.InputTokens * InputUsdPerMillion + usage.OutputTokens * OutputUsdPerMillion) / 1_000_000m;
}

public sealed record TokenUsage(long InputTokens, long OutputTokens)
{
    /// <summary>Reads the usage object of OpenAI and Anthropic responses, or one that an agent reports beside its reply.</summary>
    public static TokenUsage? Parse(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return null;
            var input = Count(usage, "input_tokens", "prompt_tokens", "inputTokens");
            var output = Count(usage, "output_tokens", "completion_tokens", "outputTokens");
            // Anthropic reports cached prompt tokens separately from input_tokens.
            return input is null || output is null ? null : new(input.Value + (Count(usage, "cache_creation_input_tokens") ?? 0) +
                (Count(usage, "cache_read_input_tokens") ?? 0), output.Value);
        }
        catch (JsonException) { return null; }
    }

    private static long? Count(JsonElement usage, params string[] names)
    {
        foreach (var name in names)
            if (usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out var count) && count is >= 0 and <= 1_000_000_000) return count;
        return null;
    }
}

/// <summary>Adds up usage across responses. One response without usage makes the total unknown, never understated.</summary>
public sealed class TokenMeter
{
    private TokenUsage _sum = new(0, 0);
    private TokenUsage _reported = new(0, 0);
    private bool _any;
    private bool _incomplete;
    private bool _reportedAny;
    public TokenUsage? Total => _any && !_incomplete ? _sum : null;
    public TokenUsage? Reported => _reportedAny ? _reported : null;
    public bool UsageComplete => _any && !_incomplete;

    public void Add(TokenUsage? usage)
    {
        _any = true;
        if (usage is null) _incomplete = true;
        else
        {
            _reportedAny = true;
            _sum = new(_sum.InputTokens + usage.InputTokens, _sum.OutputTokens + usage.OutputTokens);
            _reported = new(_reported.InputTokens + usage.InputTokens, _reported.OutputTokens + usage.OutputTokens);
        }
    }
}
