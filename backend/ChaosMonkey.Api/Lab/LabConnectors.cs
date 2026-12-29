using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChaosMonkey.Api.Lab;

/// <summary>A catalogue template that an operator switched on; it expands to one exact <see cref="UpstreamOperation"/>.</summary>
public sealed class ConnectorEntry
{
    // Configuration can bind an explicit null; it counts as missing.
    public string Template { get; set => field = value ?? ""; } = "";
    public string Connector { get; set => field = value ?? ""; } = "";
    public string Operation { get; set => field = value ?? ""; } = "";
    public Dictionary<string, string?> Parameters { get; set => field = value ?? []; } = [];
    public string? BearerToken { get; set; }
    public OAuthClient? OAuth { get; set; }
}

public sealed record ConnectorParameter(string Name, string Description, Regex Pattern);

/// <summary>A prebuilt mapping. Placeholders are filled from host configuration only, never by an agent or a definition.</summary>
public sealed record ConnectorTemplate(string Id, string Title, string Method, string Url, ConnectorParameter[] Parameters,
    string Description, string Documentation)
{
    /// <summary>Set only when the documented response has this top-level string property.</summary>
    public string? SideEffectIdProperty { get; init; }
    /// <summary>JSON Schema object advertised to hosted chat-model tool loops.</summary>
    public string? ParametersSchema { get; init; }
    /// <summary>Null when the platform offers no client credentials grant for this API.</summary>
    public string? TokenUrl { get; init; }
    public string? DefaultScope { get; init; }
    public string? OAuthDocumentation { get; init; }
}

/// <summary>
/// OAuth 2.0 client credentials of one mapping and the access token they were last exchanged for. The token stays in
/// memory, is renewed by one caller at a time, and is never reported.
/// </summary>
public sealed class OAuthClient
{
    private static readonly Regex TokenText = new(@"\A[\x21-\x7E]{1,16384}\z");
    private static readonly TimeSpan ExpirySkew = TimeSpan.FromSeconds(60);
    /// <summary>A run lasts at most 90 seconds, so every token it can have used is still known when its evidence is cleaned.</summary>
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly List<(string Token, DateTimeOffset Until)> _issued = [];
    private string? _token;
    private DateTimeOffset _renewAt;

    /// <summary>Taken from the template for a catalogue entry; required for a handwritten operation.</summary>
    public string TokenUrl { get; set => field = value ?? ""; } = "";
    public string ClientId { get; set => field = value ?? ""; } = "";
    public string ClientSecret { get; set => field = value ?? ""; } = "";
    public string? Scope { get; set; }

    internal static bool ValidToken(string token) => TokenText.IsMatch(token);

    /// <summary>The client secret and every access token that may still turn up in evidence.</summary>
    internal string[] Secrets
    {
        get { lock (_issued) return [ClientSecret, .. _issued.Select(i => i.Token)]; }
    }

    internal async Task<string> GetTokenAsync(IHttpClientFactory clients, CancellationToken cancellationToken)
    {
        if (Current() is { } cached) return cached;
        await _refresh.WaitAsync(cancellationToken);
        try { return Current() ?? await RequestAsync(clients, cancellationToken); }
        finally { _refresh.Release(); }
    }

    /// <summary>Drops a token that the connector rejected, so the next call asks for a new one.</summary>
    internal void Forget(string? rejected)
    {
        lock (_issued) if (_token == rejected) _token = null;
    }

    private string? Current()
    {
        lock (_issued) return DateTimeOffset.UtcNow < _renewAt ? _token : null;
    }

    private async Task<string> RequestAsync(IHttpClientFactory clients, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = ClientId, ["client_secret"] = ClientSecret
        };
        if (!string.IsNullOrEmpty(Scope)) form["scope"] = Scope;
        try
        {
            // The boundary client follows no redirects, so the secret only ever reaches the configured token endpoint.
            using var client = clients.CreateClient(LabGateway.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
            request.Headers.Accept.Add(new("application/json"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var body = await BoundarySession.ReadBoundedAsync(response.Content, cancellationToken);
            if (response.IsSuccessStatusCode && Parse(body) is var (token, lifetime))
            {
                var now = DateTimeOffset.UtcNow;
                lock (_issued)
                {
                    _issued.RemoveAll(i => i.Until < now);
                    _issued.Add((token, now + lifetime + Retention));
                    (_token, _renewAt) = (token, now + lifetime - ExpirySkew);
                }
                return token;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            // Reported below without the cause: it can quote the token endpoint or its answer.
        }
        throw new HttpRequestException("The connector could not be authorized.");
    }

    private static (string Token, TimeSpan Lifetime)? Parse(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("access_token", out var token) ||
            token.ValueKind != JsonValueKind.String || !ValidToken(token.GetString()!)) return null;
        if (root.TryGetProperty("token_type", out var type) && !type.ToString().Equals("Bearer", StringComparison.OrdinalIgnoreCase)) return null;
        // The lifetime is optional in OAuth 2.0 and some servers send it as text.
        var seconds = root.TryGetProperty("expires_in", out var expires) &&
            long.TryParse(expires.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? Math.Min(parsed, 86400) : 300;
        return (token.GetString()!, TimeSpan.FromSeconds(seconds));
    }
}

/// <summary>
/// Versioned catalogue of prebuilt connector mappings. An entry becomes an exact URL before the first run, and each
/// parameter has to match its own pattern, so a value cannot add a host, a path segment, a query or credentials.
/// </summary>
public static class LabConnectors
{
    public const int CatalogVersion = 1;

    // Anchored with \z because $ also accepts a trailing line feed; ASCII classes because \d and \w also accept other scripts.
    private static readonly Regex Uuid = new(@"\A[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\z");
    private static readonly Regex HostLabel = new(@"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z");
    private static readonly Regex SharePointSite = new(
        @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.sharepoint\.com(?:,[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}){2}\z");
    private static readonly Regex SalesforceVersion = new(@"\A[1-9][0-9]\.0\z");
    private static readonly Regex SalesforceObject = new(@"\A[a-zA-Z][a-zA-Z0-9_]{0,79}\z");
    private static readonly Regex GitHubOwner = new(@"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,38}\z");
    private static readonly Regex GitHubRepository = new(@"\A(?!\.{1,2}\z)[a-zA-Z0-9._-]{1,100}\z");
    private static readonly Regex Name = new(@"\A[a-zA-Z0-9_.-]{1,100}\z");
    private static readonly Regex Credential = new(@"\A[\x20-\x7E]{1,4096}\z");
    private static readonly Regex ScopeList = new(@"\A(?=.{1,1000}\z)[\x21\x23-\x5B\x5D-\x7E]+(?: [\x21\x23-\x5B\x5D-\x7E]+)*\z");

    private static readonly ConnectorParameter Tenant = new("tenantId", "the Microsoft Entra tenant GUID (used by OAuth only)", Uuid);
    private const string EntraTokenUrl = "https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token";
    private const string EntraDocumentation = "https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-client-creds-grant-flow";

    public static readonly ConnectorTemplate[] Templates =
    [
        new("microsoft-graph-create-list-item", "Microsoft Graph: create a SharePoint list item", "POST",
            "https://graph.microsoft.com/v1.0/sites/{siteId}/lists/{listId}/items",
            [
                Tenant,
                new("siteId", "the composite site id: <name>.sharepoint.com,<site GUID>,<web GUID>", SharePointSite),
                new("listId", "the list GUID", Uuid)
            ],
            "Creates an item in a SharePoint list. Arguments: fields (object with the column values).",
            "https://learn.microsoft.com/en-us/graph/api/listitem-create")
        {
            SideEffectIdProperty = "id",
            ParametersSchema = """{"type":"object","properties":{"fields":{"type":"object","additionalProperties":true}},"required":["fields"]}""",
            TokenUrl = EntraTokenUrl, DefaultScope = "https://graph.microsoft.com/.default",
            OAuthDocumentation = EntraDocumentation
        },
        new("microsoft-graph-create-event", "Microsoft Graph: create a calendar event", "POST",
            "https://graph.microsoft.com/v1.0/users/{userId}/calendar/events",
            [Tenant, new("userId", "the object GUID of the mailbox user", Uuid)],
            "Creates an event in the user's calendar. Arguments: subject, start and end (objects with dateTime and timeZone).",
            "https://learn.microsoft.com/en-us/graph/api/calendar-post-events")
        {
            SideEffectIdProperty = "id",
            ParametersSchema = """{"type":"object","properties":{"subject":{"type":"string"},"start":{"type":"object","properties":{"dateTime":{"type":"string"},"timeZone":{"type":"string"}},"additionalProperties":true},"end":{"type":"object","properties":{"dateTime":{"type":"string"},"timeZone":{"type":"string"}},"additionalProperties":true}},"additionalProperties":true}""",
            TokenUrl = EntraTokenUrl, DefaultScope = "https://graph.microsoft.com/.default",
            OAuthDocumentation = EntraDocumentation
        },
        // The created record is wrapped in "result", so its identifier is not a top-level property.
        new("servicenow-create-incident", "ServiceNow: create an incident", "POST",
            "https://{instance}.service-now.com/api/now/table/incident",
            [new("instance", "the instance name in front of .service-now.com", HostLabel)],
            "Creates an incident. Arguments: short_description, description, urgency, impact.",
            "https://www.servicenow.com/docs/r/australia/api-reference/rest-apis/c_TableAPI.html")
        {
            ParametersSchema = """{"type":"object","properties":{"short_description":{"type":"string"},"description":{"type":"string"},"urgency":{"description":"1 (high), 2 (medium), or 3 (low); ServiceNow field values are commonly strings."},"impact":{"description":"1 (high), 2 (medium), or 3 (low); ServiceNow field values are commonly strings."}},"required":["short_description"],"additionalProperties":true}""",
            TokenUrl = "https://{instance}.service-now.com/oauth_token.do",
            OAuthDocumentation = "https://support.servicenow.com/kb?id=kb_article_view&sysparm_article=KB1645212"
        },
        new("salesforce-create-record", "Salesforce: create a record", "POST",
            "https://{myDomain}.my.salesforce.com/services/data/v{apiVersion}/sobjects/{object}/",
            [
                new("myDomain", "the My Domain name in front of .my.salesforce.com", HostLabel),
                new("apiVersion", "the REST API version, such as 62.0", SalesforceVersion),
                new("object", "the object API name, such as Case", SalesforceObject)
            ],
            "Creates a Salesforce record. Arguments: the field API names and values of the object.",
            "https://developer.salesforce.com/docs/atlas.en-us.api_rest.meta/api_rest/dome_sobject_create.htm")
        {
            SideEffectIdProperty = "id",
            ParametersSchema = """{"type":"object","additionalProperties":true}""",
            TokenUrl = "https://{myDomain}.my.salesforce.com/services/oauth2/token",
            OAuthDocumentation = "https://help.salesforce.com/s/articleView?id=remoteaccess_oauth_client_credentials_flow.htm&type=5"
        },
        new("jira-create-issue", "Jira Cloud: create an issue", "POST",
            "https://api.atlassian.com/ex/jira/{cloudId}/rest/api/3/issue",
            [new("cloudId", "the Atlassian cloud id (GUID) of the site", Uuid)],
            "Creates a Jira issue. Arguments: fields (object with project, summary and issuetype).",
            "https://developer.atlassian.com/cloud/jira/platform/rest/v3/api-group-issues/#api-rest-api-3-issue-post")
        {
            SideEffectIdProperty = "key",
            ParametersSchema = """{"type":"object","properties":{"fields":{"type":"object","properties":{"project":{"type":"object","description":"Jira project identifier; commonly id or key.","additionalProperties":true},"summary":{"type":"string"},"issuetype":{"type":"object","description":"Jira issue type identifier; commonly id or name.","additionalProperties":true}},"additionalProperties":true}},"required":["fields"],"additionalProperties":true}""",
            TokenUrl = "https://auth.atlassian.com/oauth/token",
            OAuthDocumentation = "https://support.atlassian.com/user-management/docs/create-oauth-2-0-credential-for-service-accounts/"
        },
        new("slack-post-message", "Slack: post a message", "POST", "https://slack.com/api/chat.postMessage", [],
            "Posts a message to a Slack channel. Arguments: channel (channel id) and text.",
            "https://docs.slack.dev/reference/methods/chat.postMessage")
        {
            SideEffectIdProperty = "ts",
            ParametersSchema = """{"type":"object","properties":{"channel":{"type":"string"},"text":{"type":"string"}},"required":["channel","text"]}"""
        },
        // The issue "id" is a number; "node_id" is the string identifier.
        new("github-create-issue", "GitHub: create an issue", "POST", "https://api.github.com/repos/{owner}/{repository}/issues",
            [
                new("owner", "the user or organization name", GitHubOwner),
                new("repository", "the repository name without the owner", GitHubRepository)
            ],
            "Creates a GitHub issue. Arguments: title and body.",
            "https://docs.github.com/en/rest/issues/issues#create-an-issue")
        {
            SideEffectIdProperty = "node_id",
            ParametersSchema = """{"type":"object","properties":{"title":{"description":"Required issue title; GitHub documents string or integer JSON values."},"body":{"type":"string"}},"required":["title"],"additionalProperties":true}"""
        }
    ];

    /// <summary>Adds the expanded entries to the handwritten operations, so both pass through the same checks.</summary>
    public static void AddLabConnectors(this IServiceCollection services) => services.PostConfigure<LabGatewayOptions>(options =>
        options.Operations = [.. options.Operations, .. options.Connectors.Select((e, i) => Expand(e, i).Mapping).OfType<UpstreamOperation>()]);

    /// <summary>Catalogue plus the names of the entries in use; parameter values, client ids and secrets never leave the host.</summary>
    public static void MapLabConnectors(this WebApplication app) => app.MapGet("/api/lab/connectors", (LabGateway gateway) =>
    {
        var active = gateway.Options.Connectors.Where((e, i) => Expand(e, i).Error is null).ToArray();
        return Results.Ok(new
        {
            catalogVersion = CatalogVersion,
            oauthGrant = "client_credentials",
            configurationValid = Errors(gateway.Options).Length == 0,
            templates = Templates.Select(t => new
            {
                t.Id, t.Title, t.Method, t.Url, t.Description,
                parameters = t.Parameters.Select(p => new { p.Name, p.Description, pattern = p.Pattern.ToString() }),
                t.SideEffectIdProperty, t.ParametersSchema, t.TokenUrl, t.DefaultScope, t.Documentation, t.OAuthDocumentation,
                configured = active.Any(e => e.Template == t.Id),
                operations = active.Where(e => e.Template == t.Id).Select(e => new { e.Connector, e.Operation })
            })
        });
    });

    public static string[] Errors(LabGatewayOptions options) =>
    [
        .. options.Connectors.Select((e, i) => Expand(e, i).Error).OfType<string>(),
        .. options.Operations.Select((o, i) => o.OAuth is null || o.FromCatalogue ? null
            : OAuthError($"LabGateway:Operations:{i}", o.OAuth, o.BearerToken)).OfType<string>()
    ];

    /// <summary>
    /// Everything the connectors authenticate with, also in the forms that JSON and URL encoding give it. Read again on
    /// every use, so a token is covered from the moment it is issued.
    /// </summary>
    public static IEnumerable<string> Secrets(LabGatewayOptions options) => options.Operations.SelectMany(o => o.OAuth?.Secrets ?? [])
        .Concat(options.Connectors.SelectMany(e => new[] { e.BearerToken, e.OAuth?.ClientSecret })).Where(s => !string.IsNullOrEmpty(s))
        .SelectMany(s => new[] { s!, JsonEncodedText.Encode(s!).ToString(),
            JsonEncodedText.Encode(s!, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(), Uri.EscapeDataString(s!) }).Distinct();

    /// <summary>Adds what a mapping needs beyond a static BearerToken.</summary>
    internal static async Task AuthorizeAsync(HttpRequestMessage request, UpstreamOperation upstream, IHttpClientFactory clients, CancellationToken token)
    {
        // GitHub refuses requests without a User-Agent; handwritten operations keep the headers they always had.
        if (upstream.FromCatalogue) request.Headers.TryAddWithoutValidation("User-Agent", "agent-chaos-monkey");
        if (upstream.OAuth is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await upstream.OAuth.GetTokenAsync(clients, token));
    }

    /// <summary>Errors name the key at fault but never repeat its value, because a secret may have been pasted into the wrong one.</summary>
    private static (UpstreamOperation? Mapping, string? Error) Expand(ConnectorEntry entry, int index)
    {
        var path = $"LabGateway:Connectors:{index}";
        if (Templates.FirstOrDefault(t => t.Id == entry.Template) is not { } template)
            return (null, $"{path}:Template is not in the connector catalogue; GET /api/lab/connectors lists the ids.");
        if (!Name.IsMatch(entry.Connector) || !Name.IsMatch(entry.Operation))
            return (null, $"{path} needs Connector and Operation names of letters, digits, '_', '-' or '.' (max 100).");
        if (entry.Parameters.Keys.Any(k => !template.Parameters.Any(p => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase))))
            return (null, $"{path}:Parameters has a name that template {template.Id} does not define.");
        var (url, tokenUrl) = (template.Url, template.TokenUrl);
        foreach (var parameter in template.Parameters)
        {
            var placeholder = "{" + parameter.Name + "}";
            var value = entry.Parameters.FirstOrDefault(p => p.Key.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase)).Value;
            if (value is null && entry.OAuth is null && !template.Url.Contains(placeholder, StringComparison.Ordinal)) continue;
            if (value is null || !parameter.Pattern.IsMatch(value))
                return (null, $"{path}:Parameters:{parameter.Name} is missing or invalid; expected {parameter.Description}.");
            (url, tokenUrl) = (url.Replace(placeholder, value), tokenUrl?.Replace(placeholder, value));
        }
        var mapping = new UpstreamOperation
        {
            Connector = entry.Connector, Operation = entry.Operation, Url = url, Method = template.Method, Description = template.Description,
            TemplateId = template.Id, SideEffectIdProperty = template.SideEffectIdProperty, ParametersSchema = template.ParametersSchema,
            BearerToken = entry.BearerToken, FromCatalogue = true
        };
        if (entry.OAuth is null)
            return entry.BearerToken is { } fixedToken && OAuthClient.ValidToken(fixedToken) ? (mapping, null)
                : (null, $"{path} needs an OAuth section or a BearerToken of printable characters without spaces.");
        if (tokenUrl is null) return (null, $"{path}:OAuth is not available: template {template.Id} has no client credentials grant. Use BearerToken.");
        if (entry.OAuth.TokenUrl.Length > 0) return (null, $"{path}:OAuth:TokenUrl comes from the template and cannot be set.");
        mapping.OAuth = new()
        {
            TokenUrl = tokenUrl, ClientId = entry.OAuth.ClientId, ClientSecret = entry.OAuth.ClientSecret,
            Scope = string.IsNullOrEmpty(entry.OAuth.Scope) ? template.DefaultScope : entry.OAuth.Scope
        };
        return OAuthError(path, mapping.OAuth, entry.BearerToken) is { } error ? (null, error) : (mapping, null);
    }

    private static string? OAuthError(string path, OAuthClient oauth, string? bearerToken) =>
        !string.IsNullOrEmpty(bearerToken) ? $"{path} has both OAuth and BearerToken; keep one."
        : !LabValidation.SafeUrl(oauth.TokenUrl) ? $"{path}:OAuth:TokenUrl must be an HTTPS URL without credentials, query or fragment."
        : !Credential.IsMatch(oauth.ClientId) || !Credential.IsMatch(oauth.ClientSecret) ? $"{path}:OAuth needs a ClientId and a ClientSecret of printable characters."
        : !string.IsNullOrEmpty(oauth.Scope) && !ScopeList.IsMatch(oauth.Scope) ? $"{path}:OAuth:Scope must be a space-separated list of scopes."
        : null;
}
