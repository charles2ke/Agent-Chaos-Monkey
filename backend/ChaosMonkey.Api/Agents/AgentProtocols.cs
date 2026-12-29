using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChaosMonkey.Api.Lab;

namespace ChaosMonkey.Api.Agents;

/// <summary>
/// Host-configured connection details for one agent under test, keyed by its exact endpoint URL.
/// Credentials and headers come from server configuration only; callers can never supply them.
/// </summary>
public sealed class AgentProfile
{
    public string Endpoint { get; set; } = "";
    public string? Name { get; set; }
    public string Protocol { get; set; } = AgentProtocols.ChaosMonkey;
    public string? ProtocolVersion { get; set; }
    public string? Model { get; set; }
    public string? ApiKey { get; set; }
    public string? AuthHeader { get; set; }
    public string? AuthScheme { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? SystemPrompt { get; set; }
    /// <summary>Output token cap. anthropic-messages requires one and defaults to 1024; the OpenAI protocols send it only when set.</summary>
    public int? MaxTokens { get; set; }
    /// <summary>openai-chat and openai-responses only: a reasoning effort such as low, medium or high.</summary>
    public string? ReasoningEffort { get; set; }
    public string? RequestTemplate { get; set; }
    public string? ReplyPath { get; set; }
    /// <summary>Price of this agent's model, used only to estimate the cost of a run.</summary>
    public TokenPrice? Price { get; set; }
}

/// <summary>The wire protocols an agent under test can speak, and the host-side rules for configuring them.</summary>
public static class AgentProtocols
{
    public const string ChaosMonkey = "chaos-monkey";
    public const string OpenAiChat = "openai-chat";
    public const string OpenAiResponses = "openai-responses";
    public const string AnthropicMessages = "anthropic-messages";
    public const string A2A = "a2a";
    public const string Http = "http";
    public static readonly string[] All = [ChaosMonkey, OpenAiChat, OpenAiResponses, AnthropicMessages, A2A, Http];
    private static readonly string[] Placeholders = ["message", "input", "scenario", "sessionId", "deliveryId", "payload"];
    // Framing and hop-by-hop headers belong to the HTTP stack; content headers belong to the request body.
    private static readonly string[] ReservedHeaders =
        ["host", "connection", "keep-alive", "transfer-encoding", "upgrade", "te", "trailer", "expect", "proxy-authorization", "proxy-connection"];

    internal static readonly Regex Placeholder = new(@"\{\{(\w+)\}\}", RegexOptions.CultureInvariant);

    /// <summary>Chat-model protocols whose tool loop the harness hosts, so every tool call crosses the chaos boundary.</summary>
    public static bool HostsToolLoop(string? protocol) => protocol is OpenAiChat or OpenAiResponses or AnthropicMessages;

    /// <summary>Whether the agent can recognize a repeated message: a custom template may leave the delivery id out.</summary>
    public static bool SendsDeliveryId(AgentProfile? profile) => profile?.RequestTemplate is not { } template ||
        Placeholder.Matches(template).Any(m => m.Groups[1].Value is "deliveryId" or "payload");

    /// <summary>Exact allowlist: plain <c>AgentEndpoints</c> entries plus every profile endpoint.</summary>
    public static IEnumerable<string> AllowedEndpoints(LabGatewayOptions options) =>
        options.AgentEndpoints.Concat(options.Agents.Select(a => a.Endpoint)).Distinct(StringComparer.Ordinal);

    public static AgentProfile? Find(LabGatewayOptions options, string? endpoint) =>
        string.IsNullOrWhiteSpace(endpoint) ? null : options.Agents.FirstOrDefault(a => a.Endpoint == endpoint.Trim());

    public static string[] EndpointErrors(LabGatewayOptions options, string? endpoint)
    {
        var profiles = string.IsNullOrWhiteSpace(endpoint) ? [] : options.Agents.Where(a => a.Endpoint == endpoint.Trim()).ToArray();
        return profiles.Length > 1 ? ["More than one LabGateway:Agents profile uses this endpoint."]
            : profiles.Length == 1 ? ConfigurationErrors(profiles[0]) : [];
    }

    /// <summary>Validation messages never echo configured values, so they are safe to return to callers.</summary>
    public static string[] ConfigurationErrors(AgentProfile profile)
    {
        var errors = new List<string>();
        if (!All.Contains(profile.Protocol)) errors.Add($"Agent protocol must be one of: {string.Join(", ", All)}.");
        if (profile.Price is { IsValid: false }) errors.Add("Agent profile prices must be between 0 and 1000000 USD per million tokens.");
        if (!LabValidation.SafeUrl(profile.Endpoint))
            errors.Add("Agent profile endpoint must be an HTTPS (or loopback HTTP) URL without credentials, query or fragment.");
        if (profile.Name?.Length > 100) errors.Add("Agent profile name exceeds 100 characters.");
        if (HostsToolLoop(profile.Protocol) && (string.IsNullOrWhiteSpace(profile.Model) || profile.Model.Length > 200))
            errors.Add("A model or deployment name (max 200 characters) is required for this protocol.");
        if (profile.ProtocolVersion is not null && !(profile.Protocol == A2A && profile.ProtocolVersion is "0.3" or "1.0"))
            errors.Add("ProtocolVersion applies only to the a2a protocol and must be 0.3 or 1.0.");
        if (profile.MaxTokens is < 1 or > 128000) errors.Add("MaxTokens must be between 1 and 128000.");
        if (!string.IsNullOrEmpty(profile.ReasoningEffort) && !(profile.Protocol is OpenAiChat or OpenAiResponses &&
                profile.ReasoningEffort.Length <= 20 && profile.ReasoningEffort.All(char.IsAsciiLetterLower)))
            errors.Add("ReasoningEffort applies only to the openai-chat and openai-responses protocols and must be a lowercase word such as low, medium or high.");
        if (profile.SystemPrompt?.Length > 16000) errors.Add("SystemPrompt exceeds 16000 characters.");
        if (!Printable(profile.ApiKey)) errors.Add("ApiKey must be printable ASCII of at most 4096 characters.");
        if (!string.IsNullOrEmpty(profile.AuthHeader) && !HeaderName(profile.AuthHeader))
            errors.Add("AuthHeader must be a valid, non-reserved HTTP header name.");
        if (!string.IsNullOrEmpty(profile.AuthScheme) && !Token(profile.AuthScheme))
            errors.Add("AuthScheme must be an HTTP token such as Bearer, or empty to send the raw key.");
        if (profile.Headers.Count > 20 || profile.Headers.Any(h => !HeaderName(h.Key) || h.Value is null || !Printable(h.Value) ||
                string.Equals(h.Key, AuthHeader(profile), StringComparison.OrdinalIgnoreCase)))
            errors.Add("Headers allows at most 20 valid, non-reserved names with printable values, excluding the auth header.");
        if (profile.Protocol != Http && (profile.RequestTemplate is not null || profile.ReplyPath is not null))
            errors.Add("RequestTemplate and ReplyPath apply only to the http protocol.");
        if (profile.RequestTemplate is not null && !ValidTemplate(profile.RequestTemplate))
            errors.Add("RequestTemplate must be a JSON object of at most 16384 characters using only {{message}}, {{input}}, {{scenario}}, {{sessionId}}, {{deliveryId}} or {{payload}} placeholders.");
        if (profile.ReplyPath is not null && (profile.ReplyPath.Length is 0 or > 500 || profile.ReplyPath.Split('.').Any(s => s.Length == 0)))
            errors.Add("ReplyPath must be dot-separated property names, array indexes or * wildcards.");
        return errors.ToArray();
    }

    /// <summary>Host-held values that must never appear in evidence. Short values are included for credential headers.</summary>
    public static IEnumerable<string?> Secrets(LabGatewayOptions options) =>
        options.Agents.SelectMany(a => a.Headers.Where(h => h.Value?.Length >= 8 || IsCredentialHeader(h.Key))
            .Select(h => h.Value).Append(a.ApiKey)).Concat(LabConnectors.Secrets(options));

    public static bool ValidSchema(string? schema)
    {
        if (schema is null) return true;
        try { return schema.Length <= 16384 && JsonNode.Parse(schema) is JsonObject; }
        catch (JsonException) { return false; }
    }

    public static string AuthHeader(AgentProfile profile) => string.IsNullOrEmpty(profile.AuthHeader)
        ? profile.Protocol == AnthropicMessages ? "x-api-key" : "Authorization"
        : profile.AuthHeader;

    /// <summary>Bearer for the Authorization header; any other header carries the raw key unless a scheme is configured.</summary>
    public static string AuthScheme(AgentProfile profile) => profile.AuthScheme ??
        (AuthHeader(profile).Equals("Authorization", StringComparison.OrdinalIgnoreCase) ? "Bearer" : "");

    /// <summary>Adds profile headers and the credential. A caller-supplied key replaces the profile key, not its header.</summary>
    public static void ApplyHeaders(HttpRequestMessage request, AgentProfile? profile, string? apiKey)
    {
        if (profile is not null)
            foreach (var (name, value) in profile.Headers) request.Headers.TryAddWithoutValidation(name, value);
        var key = string.IsNullOrWhiteSpace(apiKey) ? profile?.ApiKey : apiKey.Trim();
        if (string.IsNullOrEmpty(key)) return;
        var scheme = profile is null ? "Bearer" : AuthScheme(profile);
        request.Headers.TryAddWithoutValidation(profile is null ? "Authorization" : AuthHeader(profile),
            scheme.Length == 0 ? key : scheme + " " + key);
    }

    private static bool Printable(string? value) => value is null || (value.Length <= 4096 && value.All(c => c is >= ' ' and <= '~'));
    private static bool Token(string value) => value.Length is > 0 and <= 100 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));
    private static bool HeaderName(string name) => Token(name) && !ReservedHeaders.Contains(name.ToLowerInvariant()) &&
        !name.StartsWith("content-", StringComparison.OrdinalIgnoreCase);
    private static bool IsCredentialHeader(string name)
    {
        var compact = new string(name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return compact.Contains("authorization", StringComparison.Ordinal) ||
            compact.Contains("apikey", StringComparison.Ordinal) ||
            compact.Contains("accesskey", StringComparison.Ordinal) ||
            compact.Contains("authkey", StringComparison.Ordinal) ||
            compact.Contains("agentkey", StringComparison.Ordinal) ||
            compact.Contains("clientkey", StringComparison.Ordinal) ||
            compact.Contains("subscriptionkey", StringComparison.Ordinal) ||
            compact.Contains("token", StringComparison.Ordinal) ||
            compact.Contains("bearer", StringComparison.Ordinal) ||
            compact.Contains("secret", StringComparison.Ordinal) ||
            compact.Contains("password", StringComparison.Ordinal) ||
            compact.Contains("credential", StringComparison.Ordinal) ||
            compact is "auth" or "xauth";
    }

    private static bool ValidTemplate(string template)
    {
        if (template.Length > 16384) return false;
        try { if (JsonNode.Parse(template) is not JsonObject) return false; }
        catch (JsonException) { return false; }
        return Placeholder.Matches(template).All(m => Placeholders.Contains(m.Groups[1].Value));
    }
}
