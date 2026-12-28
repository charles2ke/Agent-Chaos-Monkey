namespace ChaosMonkey.Api.Enterprise;

public static class EnterpriseRoles
{
    /// <summary>Reads only.</summary>
    public const string Viewer = "viewer";
    /// <summary>Also runs experiments, imports and reviews results, and sets baselines.</summary>
    public const string Editor = "editor";
    /// <summary>Also deletes shared history.</summary>
    public const string Admin = "admin";
    public static readonly string[] All = [Viewer, Editor, Admin];
}

/// <summary>A person or service with a key of its own, so that shared history shows who did what.</summary>
public sealed class EnterpriseUser
{
    public string Name { get; set => field = value ?? ""; } = "";
    public string ApiKey { get; set => field = value ?? ""; } = "";
    public string Role { get; set => field = value ?? ""; } = EnterpriseRoles.Viewer;
}

/// <summary>Whoever presented a valid key.</summary>
public sealed record EnterpriseCaller(string Name, string Role)
{
    public static readonly EnterpriseCaller SharedKey = new("shared-key", EnterpriseRoles.Admin);
    public static readonly EnterpriseCaller Anonymous = new("anonymous", EnterpriseRoles.Viewer);
}

/// <summary>
/// Controls the operational guardrails an enterprise deployment needs: an optional shared key in
/// front of the API, a per-caller request budget and the correlation header used for tracing.
/// Defaults keep the local demo usable, so the key gate is opt-in through configuration.
/// </summary>
public sealed class EnterpriseOptions
{
    public const string SectionName = "Enterprise";
    public const string DefaultCorrelationHeader = "X-Correlation-Id";
    public const int MaxRateLimitWindowSeconds = 86400;
    public const int MaxCorrelationHeaderLength = 128;
    public const int MinUserKeyLength = 16;
    private static readonly string[] ReservedCorrelationHeaders =
    [
        EnterpriseExtensions.ApiKeyHeader,
        "Authorization",
        "Cookie",
        "Set-Cookie",
        "Retry-After",
        "X-Content-Type-Options",
        "X-Frame-Options",
        "Referrer-Policy",
        "Cross-Origin-Resource-Policy",
        "Content-Security-Policy"
    ];

    /// <summary>
    /// Shared key required in the <c>X-Api-Key</c> header. Configuration takes precedence; if it is
    /// null or blank, the ambient <c>CHAOS_MONKEY_API_KEY</c> value is used when present.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>Keys of individual callers. They work beside the shared key, which acts as an admin.</summary>
    public EnterpriseUser[] Users { get; set => field = value ?? []; } = [];

    /// <summary>Requests allowed per caller within <see cref="RateLimitWindowSeconds"/>. Zero disables limiting.</summary>
    public int RateLimitPermitsPerWindow { get; set; } = 600;

    /// <summary>Length of the fixed rate limiting window, in seconds.</summary>
    public int RateLimitWindowSeconds { get; set; } = 60;

    /// <summary>Header carrying a caller supplied correlation identifier, echoed on every response.</summary>
    public string CorrelationHeader { get; set; } = DefaultCorrelationHeader;

    /// <summary>Configuration wins over the ambient variable; a blank value in either place means no gate.</summary>
    public static string? ResolveApiKey(string? configured, string? ambient) =>
        !string.IsNullOrWhiteSpace(configured) ? configured
        : string.IsNullOrWhiteSpace(ambient) ? null
        : ambient;

    public bool RequiresApiKey => Keys.Any();

    /// <summary>Every accepted key and whom it identifies.</summary>
    public IEnumerable<(string Key, EnterpriseCaller Caller)> Keys =>
        Users.Select(u => (u.ApiKey, new EnterpriseCaller(u.Name, u.Role)))
            .Concat(string.IsNullOrWhiteSpace(ApiKey) ? [] : [(ApiKey, EnterpriseCaller.SharedKey)]);

    // IsValid guarantees the configured window is positive before this is observed at runtime.
    public bool RateLimitEnabled => RateLimitPermitsPerWindow > 0;

    public static bool IsValid(EnterpriseOptions options) =>
        options.RateLimitPermitsPerWindow >= 0 &&
        options.RateLimitWindowSeconds is > 0 and <= MaxRateLimitWindowSeconds &&
        IsValidCorrelationHeader(options.CorrelationHeader);

    public static bool HasValidUsers(EnterpriseOptions options) =>
        options.Users.All(u => u.Name.Length is > 0 and <= 100 &&
            u.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '@') &&
            u.ApiKey.Length >= MinUserKeyLength && u.ApiKey.All(c => c is > ' ' and <= '~') &&
            EnterpriseRoles.All.Contains(u.Role)) &&
        options.Keys.DistinctBy(k => k.Key, StringComparer.Ordinal).Count() == options.Keys.Count() &&
        options.Keys.DistinctBy(k => k.Caller.Name, StringComparer.OrdinalIgnoreCase).Count() == options.Keys.Count();

    public static bool IsValidCorrelationHeader(string? value)
    {
        var header = value?.Trim();
        return !string.IsNullOrEmpty(header) &&
            header.Length <= MaxCorrelationHeaderLength &&
            header.All(IsHeaderTokenCharacter) &&
            !ReservedCorrelationHeaders.Contains(header, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsHeaderTokenCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value) ||
        value is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
}
