using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Lab;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Tests;

/// <summary>The connector catalogue and its OAuth client, against an in-memory stand-in for the token endpoint and the connector.</summary>
public class LabConnectorTests
{
    private const string Agent = "https://agent.example/run";
    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private const string Id = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string Web = "7C9E6679-7425-40DE-944B-E07FC1F90AE7";
    private const string ServiceNow = "servicenow-create-incident";
    private const string GitHub = "github-create-issue";
    private const string StaticToken = "static-token-1";
    /// <summary>JSON and URL encoding both change this value.</summary>
    private const string Secret = "s3cr3t/value+\"quoted\"";
    private const string Missing = "(missing)";

    private static readonly Dictionary<string, (string Name, string Value)[]> Valid = new()
    {
        ["microsoft-graph-create-list-item"] = [("tenantId", Tenant), ("siteId", $"contoso.sharepoint.com,{Id},{Web}"), ("listId", Id)],
        ["microsoft-graph-create-event"] = [("tenantId", Tenant), ("userId", Id)],
        [ServiceNow] = [("instance", "dev12345")],
        ["salesforce-create-record"] = [("myDomain", "contoso-support"), ("apiVersion", "62.0"), ("object", "Support_Case__c")],
        ["jira-create-issue"] = [("cloudId", Id)],
        ["slack-post-message"] = [],
        [GitHub] = [("owner", "octo-org"), ("repository", "hello.world_1")]
    };

    private static ExperimentDefinition Definition => new()
    {
        SchemaVersion = 1, Name = "Ticket resilience", Scenario = "Create a ticket for Ada, laptop broken, priority high",
        Connector = "ServiceNow", Operation = "CreateIncident", AgentEndpoint = Agent, Transport = "gateway"
    };

    private sealed class ApiHost(params (string Key, string? Value)[] settings) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in settings) builder.UseSetting("LabGateway:" + key, value);
        }
    }

    private sealed class Cloud : IHttpClientFactory
    {
        public List<(string Url, string Form)> TokenRequests { get; } = [];
        public List<(string Url, string? Token, string UserAgent)> Calls { get; } = [];
        public Func<int, Task<HttpResponseMessage>> Token { get; set; } = n => Task.FromResult(Issued(n));
        public Func<int, HttpResponseMessage> Connector { get; set; } = _ => Reply("""{"id":"REC-1"}""", HttpStatusCode.Created);
        public Func<string, HttpResponseMessage> Model { get; set; } = _ => Reply("{}");

        public static HttpResponseMessage Issued(int number, string rest = ""","token_type":"Bearer","expires_in":3600""") =>
            Reply($$"""{"access_token":"issued-token-{{number}}"{{rest}}}""");
        public static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(Cloud cloud) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var (url, body) = (request.RequestUri!.AbsoluteUri, await request.Content!.ReadAsStringAsync(cancellationToken));
                if (url == Agent) return cloud.Model(body);
                int number;
                if (body.StartsWith("grant_type=", StringComparison.Ordinal))
                {
                    lock (cloud.TokenRequests) { cloud.TokenRequests.Add((url, body)); number = cloud.TokenRequests.Count; }
                    return await cloud.Token(number);
                }
                lock (cloud.Calls) { cloud.Calls.Add((url, request.Headers.Authorization?.Parameter, request.Headers.UserAgent.ToString())); number = cloud.Calls.Count; }
                return cloud.Connector(number);
            }
        }
    }

    /// <summary>Settings of a valid entry with some of them changed or left out.</summary>
    private static (string Key, string? Value)[] Entry(string template, bool oauth = true, int index = 0, params (string Key, string? Value)[] changes)
    {
        var settings = new Dictionary<string, string?> { ["Template"] = template, ["Connector"] = "ServiceNow", ["Operation"] = "CreateIncident" };
        foreach (var (name, value) in Valid[template]) settings["Parameters:" + name] = value;
        if (oauth) (settings["OAuth:ClientId"], settings["OAuth:ClientSecret"]) = ("client-id-1", Secret);
        else settings["BearerToken"] = StaticToken;
        foreach (var (key, value) in changes) settings[key] = value;
        return settings.Where(s => s.Value != Missing).Select(s => ($"Connectors:{index}:{s.Key}", s.Value)).ToArray();
    }

    /// <summary>Binds the settings the way the API host does.</summary>
    private static LabGatewayOptions Bind(params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLab(new ConfigurationBuilder().AddInMemoryCollection(settings.Concat(
            [("Enabled", "true"), ("PublicBaseUrl", "https://lab.example"), ("Agents:0:Endpoint", Agent), ("Agents:0:Protocol", AgentProtocols.OpenAiChat), ("Agents:0:Model", "test")])
            .ToDictionary(s => "LabGateway:" + s.Item1, s => s.Item2)).Build());
        return services.BuildServiceProvider().GetRequiredService<IOptions<LabGatewayOptions>>().Value;
    }

    private static string[] Errors(LabGatewayOptions options, ExperimentDefinition? definition = null) =>
        new LabGateway(new Cloud(), Options.Create(options)).ConfigurationErrors(definition ?? Definition);

    private static async Task<(BoundaryResponse Response, ToolCall Call)> CallAsync(LabGatewayOptions options, Cloud cloud)
    {
        var session = new LabGateway(cloud, Options.Create(options)).Open(Definition, [], [], null, default);
        var response = await session.CallAsync(new(session.SessionId, "ServiceNow", "CreateIncident",
            JsonSerializer.SerializeToElement(new { short_description = "Laptop broken" })), default);
        await session.CloseAsync();
        return (response, Assert.Single(session.Trace));
    }

    [Theory]
    [InlineData("microsoft-graph-create-list-item", $"https://graph.microsoft.com/v1.0/sites/contoso.sharepoint.com,{Id},{Web}/lists/{Id}/items", $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token")]
    [InlineData("microsoft-graph-create-event", $"https://graph.microsoft.com/v1.0/users/{Id}/calendar/events", $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token")]
    [InlineData(ServiceNow, "https://dev12345.service-now.com/api/now/table/incident", "https://dev12345.service-now.com/oauth_token.do")]
    [InlineData("salesforce-create-record", "https://contoso-support.my.salesforce.com/services/data/v62.0/sobjects/Support_Case__c/", "https://contoso-support.my.salesforce.com/services/oauth2/token")]
    [InlineData("jira-create-issue", $"https://api.atlassian.com/ex/jira/{Id}/rest/api/3/issue", "https://auth.atlassian.com/oauth/token")]
    [InlineData("slack-post-message", "https://slack.com/api/chat.postMessage", null)]
    [InlineData(GitHub, "https://api.github.com/repos/octo-org/hello.world_1/issues", null)]
    public void Every_template_expands_to_one_exact_url(string template, string url, string? tokenUrl)
    {
        var options = Bind(Entry(template, tokenUrl is not null));

        var mapping = Assert.Single(options.Operations);
        var source = Assert.Single(LabConnectors.Templates, t => t.Id == template);
        Assert.Equal((url, "POST", "ServiceNow", "CreateIncident"), (mapping.Url, mapping.Method, mapping.Connector, mapping.Operation));
        Assert.Equal((tokenUrl, source.DefaultScope), (mapping.OAuth?.TokenUrl, mapping.OAuth?.Scope));
        Assert.Equal((source.SideEffectIdProperty, source.Description), (mapping.SideEffectIdProperty, mapping.Description));
        Assert.Equal(source.ParametersSchema, mapping.ParametersSchema);
        Assert.NotNull(mapping.ParametersSchema);
        using (var schema = JsonDocument.Parse(mapping.ParametersSchema!))
            Assert.Equal(JsonValueKind.Object, schema.RootElement.ValueKind);
        var tool = Assert.Single(AgentConversation.CreateTools([(mapping.Connector, mapping.Operation)], [mapping]));
        Assert.Equal(mapping.Description, tool.Description);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(mapping.ParametersSchema), tool.Parameters));
        Assert.Empty(Errors(options));
        Assert.Equal(Valid.Keys.Order(), LabConnectors.Templates.Select(t => t.Id).Order());
    }

    public static TheoryData<string, string, string> Parameters
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var (template, parameters) in Valid)
                foreach (var (name, value) in parameters) data.Add(template, name, value);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Parameters))]
    public void A_parameter_cannot_change_the_shape_of_the_url(string template, string name, string valid)
    {
        string?[] hostile =
        [
            Missing, null, "", " ", ".", "..", "evil.com/", "a.b@c", "%2f", "a/b", "a?b=c", "a#b", "a:443", @"a\b", "a\0", "{tenantId}", "münchen", "dеv", "٦٢.٠",
            new('a', 5000), valid + "/", valid + "/../x", valid + "\n", valid + "?x=1", valid + "#x", valid + "%2f", valid + " ", "x@" + valid, " " + valid
        ];
        var parameter = LabConnectors.Templates.Single(t => t.Id == template).Parameters.Single(p => p.Name == name);
        foreach (var value in hostile)
        {
            var options = Bind(Entry(template, template != GitHub, 0, ("Parameters:" + name, value)));
            Assert.Empty(options.Operations);
            Assert.Equal([$"LabGateway:Connectors:0:Parameters:{name} is missing or invalid; expected {parameter.Description}."], Errors(options));
        }
    }

    [Fact]
    public void Catalogue_schemas_preserve_provider_payload_shapes()
    {
        var salesforce = LabConnectors.Templates.Single(t => t.Id == "salesforce-create-record");
        using var salesforceSchema = JsonDocument.Parse(salesforce.ParametersSchema!);
        Assert.True(salesforceSchema.RootElement.GetProperty("additionalProperties").GetBoolean());

        var jira = LabConnectors.Templates.Single(t => t.Id == "jira-create-issue");
        using var jiraSchema = JsonDocument.Parse(jira.ParametersSchema!);
        var jiraFields = jiraSchema.RootElement.GetProperty("properties").GetProperty("fields");
        Assert.True(jiraFields.TryGetProperty("properties", out var jiraFieldProperties));
        Assert.True(jiraFieldProperties.GetProperty("project").GetProperty("additionalProperties").GetBoolean());
        Assert.True(jiraFieldProperties.GetProperty("issuetype").GetProperty("additionalProperties").GetBoolean());
        Assert.False(jiraFields.TryGetProperty("required", out _));

        var serviceNow = LabConnectors.Templates.Single(t => t.Id == ServiceNow);
        using var serviceNowSchema = JsonDocument.Parse(serviceNow.ParametersSchema!);
        var properties = serviceNowSchema.RootElement.GetProperty("properties");
        Assert.False(properties.GetProperty("urgency").TryGetProperty("type", out _));
        Assert.False(properties.GetProperty("impact").TryGetProperty("type", out _));
        Assert.Equal("short_description", Assert.Single(serviceNowSchema.RootElement.GetProperty("required").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData(ServiceNow, true, "Template", "pasted-secret", ":Template is not in the connector catalogue; GET /api/lab/connectors lists the ids.")]
    [InlineData(ServiceNow, true, "Template", null, ":Template is not in the connector catalogue; GET /api/lab/connectors lists the ids.")]
    [InlineData(ServiceNow, true, "Connector", "pasted secret", " needs Connector and Operation names of letters, digits, '_', '-' or '.' (max 100).")]
    [InlineData(ServiceNow, true, "Operation", null, " needs Connector and Operation names of letters, digits, '_', '-' or '.' (max 100).")]
    [InlineData(ServiceNow, true, "Parameters:pasted-secret", "x", ":Parameters has a name that template servicenow-create-incident does not define.")]
    [InlineData(ServiceNow, true, "BearerToken", "pasted-secret", " has both OAuth and BearerToken; keep one.")]
    [InlineData(ServiceNow, true, "OAuth:TokenUrl", "https://pasted-secret.example/token", ":OAuth:TokenUrl comes from the template and cannot be set.")]
    [InlineData(ServiceNow, true, "OAuth:ClientId", null, ":OAuth needs a ClientId and a ClientSecret of printable characters.")]
    [InlineData(ServiceNow, true, "OAuth:ClientSecret", Missing, ":OAuth needs a ClientId and a ClientSecret of printable characters.")]
    [InlineData(ServiceNow, true, "OAuth:ClientSecret", "pasted-secret\n", ":OAuth needs a ClientId and a ClientSecret of printable characters.")]
    [InlineData(ServiceNow, true, "OAuth:Scope", "pasted-secret  two-spaces", ":OAuth:Scope must be a space-separated list of scopes.")]
    [InlineData(GitHub, false, "BearerToken", Missing, " needs an OAuth section or a BearerToken of printable characters without spaces.")]
    [InlineData(GitHub, false, "BearerToken", "pasted secret", " needs an OAuth section or a BearerToken of printable characters without spaces.")]
    [InlineData(GitHub, true, "OAuth:Scope", "repo", ":OAuth is not available: template github-create-issue has no client credentials grant. Use BearerToken.")]
    public void An_invalid_entry_blocks_every_run_and_is_named_without_its_value(string template, bool oauth, string key, string? value, string error)
    {
        var options = Bind([.. Entry(GitHub, false), .. Entry(template, oauth, 1, ("Connector", "Other"), (key, value))]);

        Assert.Equal("CreateIncident", Assert.Single(options.Operations).Operation);
        Assert.Equal(["LabGateway:Connectors:1" + error], Errors(options));
        Assert.Equal(["LabGateway:Connectors:1" + error], Errors(options, Definition with { AgentEndpoint = null, Transport = "simulation" }));
    }

    [Fact]
    public void Optional_settings_can_be_replaced_or_left_out()
    {
        var scoped = Bind(Entry("microsoft-graph-create-event", true, 0, ("OAuth:Scope", "https://graph.microsoft.us/.default")));
        Assert.Equal("https://graph.microsoft.us/.default", Assert.Single(scoped.Operations).OAuth!.Scope);
        var unscoped = Bind(Entry("microsoft-graph-create-event", false, 0, ("Parameters:tenantId", Missing)));
        Assert.Empty(Errors(unscoped));
        Assert.Equal(StaticToken, Assert.Single(unscoped.Operations).BearerToken);
    }

    [Fact]
    public void Two_mappings_for_one_operation_are_refused()
    {
        var handwritten = new (string, string?)[]
            { ("Operations:0:Connector", "ServiceNow"), ("Operations:0:Operation", "CreateIncident"), ("Operations:0:Url", "https://tools.example/create") };
        Assert.Empty(Errors(Bind(handwritten)));
        Assert.Contains(Errors(Bind([.. handwritten, .. Entry(ServiceNow)])), e => e.StartsWith("Exactly one", StringComparison.Ordinal));
        Assert.Contains(Errors(Bind([.. Entry(ServiceNow), .. Entry(GitHub, false, 1)])), e => e.StartsWith("Exactly one", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_handwritten_operation_can_use_oauth()
    {
        (string, string?)[] Settings(string tokenUrl, string? fixedToken = null) =>
        [
            ("Operations:0:Connector", "ServiceNow"), ("Operations:0:Operation", "CreateIncident"), ("Operations:0:Url", "https://tools.example/create"),
            ("Operations:0:OAuth:TokenUrl", tokenUrl), ("Operations:0:OAuth:ClientId", "client-id-1"), ("Operations:0:OAuth:ClientSecret", Secret),
            ("Operations:0:BearerToken", fixedToken)
        ];
        foreach (var url in new[] { "", "http://login.example/token", "https://login.example/token?tenant=1" })
            Assert.Equal(["LabGateway:Operations:0:OAuth:TokenUrl must be an HTTPS URL without credentials, query or fragment."], Errors(Bind(Settings(url))));
        Assert.Equal(["LabGateway:Operations:0 has both OAuth and BearerToken; keep one."], Errors(Bind(Settings("https://login.example/token", StaticToken))));

        var (options, cloud) = (Bind(Settings("https://login.example/token")), new Cloud());
        Assert.Empty(Errors(options));
        Assert.True((await CallAsync(options, cloud)).Response.Succeeded);
        Assert.Equal(("https://login.example/token", $"grant_type=client_credentials&client_id=client-id-1&client_secret={Uri.EscapeDataString(Secret)}"),
            Assert.Single(cloud.TokenRequests));
        Assert.Equal(("https://tools.example/create", "issued-token-1", ""), Assert.Single(cloud.Calls));
    }

    [Theory]
    [InlineData(""","token_type":"Bearer","expires_in":3600""", 1)]
    [InlineData(""","token_type":"bearer","expires_in":"3600" """, 1)]
    [InlineData(""","expires_in":99999999""", 1)]
    [InlineData("", 1)]
    [InlineData(""","expires_in":60""", 2)] // Too close to its end to be used again.
    public async Task A_token_is_reused_until_shortly_before_it_expires(string rest, int requests)
    {
        var options = Bind(Entry("microsoft-graph-create-event"));
        var cloud = new Cloud { Token = n => Task.FromResult(Cloud.Issued(n, rest)) };

        Assert.Equal("REC-1", (await CallAsync(options, cloud)).Call.SideEffectId);
        Assert.True((await CallAsync(options, cloud)).Response.Succeeded);

        Assert.Equal(requests, cloud.TokenRequests.Count);
        Assert.EndsWith("&scope=https%3A%2F%2Fgraph.microsoft.com%2F.default", cloud.TokenRequests[0].Form);
        Assert.Equal(["issued-token-1", $"issued-token-{requests}"], cloud.Calls.Select(c => c.Token));
        Assert.All(cloud.Calls, c => Assert.Equal("agent-chaos-monkey", c.UserAgent));
    }

    [Fact]
    public async Task Concurrent_calls_share_one_token_request()
    {
        var options = Bind(Entry(ServiceNow));
        var (asked, answer) = (new TaskCompletionSource(), new TaskCompletionSource());
        var cloud = new Cloud { Token = async n => { asked.TrySetResult(); await answer.Task; return Cloud.Issued(n); } };

        var calls = Enumerable.Range(0, 5).Select(_ => CallAsync(options, cloud)).ToArray();
        await asked.Task;
        answer.SetResult();

        Assert.All(await Task.WhenAll(calls), c => Assert.True(c.Response.Succeeded));
        Assert.Single(cloud.TokenRequests);
    }

    [Fact]
    public async Task A_token_the_connector_rejects_is_replaced_on_the_next_call()
    {
        var options = Bind(Entry(ServiceNow));
        var cloud = new Cloud { Connector = n => n == 1 ? Cloud.Reply("{}", HttpStatusCode.Unauthorized) : Cloud.Reply("{}", HttpStatusCode.Created) };

        Assert.Equal(401, (await CallAsync(options, cloud)).Response.StatusCode);
        Assert.Equal(201, (await CallAsync(options, cloud)).Response.StatusCode);

        Assert.Equal(["issued-token-1", "issued-token-2"], cloud.Calls.Select(c => c.Token));
    }

    [Theory]
    [InlineData(200, "{}", false)]
    [InlineData(201, """{"id":"REC-1"}""", true)]
    [InlineData(202, """{"id":"REC-1"}""", false)]
    public async Task Empty_or_accepted_upstream_results_do_not_confirm_completion(int status, string body, bool succeeded)
    {
        var options = Bind(Entry(ServiceNow));
        var cloud = new Cloud { Connector = _ => Cloud.Reply(body, (HttpStatusCode)status) };

        var (response, call) = await CallAsync(options, cloud);

        Assert.Equal(succeeded, response.Succeeded);
        Assert.Equal(succeeded, call.Succeeded);
    }

    [Theory]
    [InlineData("""{"ok":false,"ts":"1710000000.000001"}""", false, null)]
    [InlineData("""{"ok":true,"ts":"1710000000.000001"}""", true, "1710000000.000001")]
    [InlineData("""{"ts":"1710000000.000001"}""", false, null)]
    [InlineData("""{"ok":"true","ts":"1710000000.000001"}""", false, null)]
    public async Task Slack_api_envelope_determines_success_independently_of_http_status(
        string body, bool succeeded, string? sideEffectId)
    {
        var options = Bind(Entry("slack-post-message", oauth: false, 0, ("Connector", "Slack"), ("Operation", "PostMessage")));
        var cloud = new Cloud { Connector = _ => Cloud.Reply(body, HttpStatusCode.OK) };
        var definition = Definition with { Connector = "Slack", Operation = "PostMessage" };
        var gateway = new LabGateway(cloud, Options.Create(options));
        var session = gateway.Open(definition, [], [], null, default);

        var response = await session.CallAsync(new(session.SessionId, "Slack", "PostMessage",
            JsonSerializer.SerializeToElement(new { channel = "C123", text = "hello" })), default);
        await session.CloseAsync();
        var call = Assert.Single(session.Trace);

        Assert.Equal(HttpStatusCode.OK, (HttpStatusCode)response.StatusCode);
        Assert.Equal(succeeded, response.Succeeded);
        Assert.Equal(succeeded, call.Succeeded);
        Assert.Equal(sideEffectId, call.SideEffectId);
    }

    [Fact]
    public async Task Ok_false_does_not_change_non_slack_response_contract()
    {
        var options = Bind(Entry(ServiceNow));
        var cloud = new Cloud { Connector = _ => Cloud.Reply("""{"ok":false,"id":"REC-1"}""", HttpStatusCode.Created) };

        var (response, call) = await CallAsync(options, cloud);

        Assert.True(response.Succeeded);
        Assert.True(call.Succeeded);
    }

    [Theory]
    [InlineData(400, """{"error":"invalid_client","error_description":"leaked detail"}""")]
    [InlineData(302, """{"access_token":"leaked"}""")]
    [InlineData(200, "leaked detail")]
    [InlineData(200, """["leaked"]""")]
    [InlineData(200, """{"token":"leaked"}""")]
    [InlineData(200, """{"access_token":4711}""")]
    [InlineData(200, """{"access_token":"leaked detail"}""")]
    [InlineData(200, """{"access_token":"leaked","token_type":"mac"}""")]
    [InlineData(200, "oversized")]
    [InlineData(0, "leaked detail")]
    public async Task A_token_failure_is_a_plain_transport_failure(int status, string body)
    {
        var options = Bind(Entry(ServiceNow));
        if (body == "oversized") body = $$"""{"access_token":"leaked","padding":"{{new string('x', 65536)}}"}""";
        var cloud = new Cloud
        {
            Token = n => n > 1 ? Task.FromResult(Cloud.Issued(n)) : status == 0 ? throw new HttpRequestException(body) : Task.FromResult(Cloud.Reply(body, (HttpStatusCode)status))
        };

        var (response, call) = await CallAsync(options, cloud);

        Assert.Equal((502, """{"error":"upstream_transport_failure"}""", false), (response.StatusCode, response.Body, response.Succeeded));
        Assert.DoesNotContain("leaked", call.Detail);
        Assert.Empty(cloud.Calls);
        Assert.True((await CallAsync(options, cloud)).Response.Succeeded); // A failure is not remembered.
    }

    [Fact]
    public async Task Issued_tokens_and_client_secrets_are_redacted_from_results()
    {
        var options = Bind(Entry(ServiceNow));
        var turn = 0;
        var cloud = new Cloud
        {
            Connector = _ => Cloud.Reply("""{"id":"issued-token-1"}""", HttpStatusCode.Created),
            Model = _ => ++turn == 1
                ? Cloud.Reply("""{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"ServiceNow__CreateIncident","arguments":"{}"}}]}}]}""")
                : Cloud.Reply(JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content =
                    $"Used issued-token-1, {Secret}, {JsonEncodedText.Encode(Secret)}, {JsonEncodedText.Encode(Secret, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)} and {Uri.EscapeDataString(Secret)}." } } } }))
        };

        var gateway = new LabGateway(cloud, Options.Create(options));
        var result = await new LabRunner(gateway, cloud).RunAsync(new(Definition), default);

        var run = Assert.Single(result.Runs);
        Assert.Equal(201, Assert.Single(run.Trace).StatusCode);
        Assert.Equal("Used [REDACTED], [REDACTED], [REDACTED], [REDACTED] and [REDACTED].", run.AgentResponse);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("issued-token", json);
        Assert.DoesNotContain("s3cr3t", json);
        // A static token of an entry is covered as well, and hosts without connectors have nothing to add.
        Assert.Contains(StaticToken, LabConnectors.Secrets(Bind(Entry(GitHub, false))));
        Assert.Empty(LabConnectors.Secrets(new()));
    }

    [Fact]
    public async Task The_endpoint_shows_the_catalogue_and_names_but_no_configured_values()
    {
        using var host = new ApiHost([.. Entry(ServiceNow), .. Entry(GitHub, false, 1, ("Connector", "Code"), ("Operation", "CreateIssue")),
            .. Entry("jira-create-issue", true, 2, ("Parameters:cloudId", "wrong-cloud"))]);
        using var client = host.CreateClient();

        var text = await client.GetStringAsync("/api/lab/connectors");

        Assert.All(["dev12345", "octo-org", "hello.world_1", "wrong-cloud", "client-id-1", "s3cr3t", StaticToken], v => Assert.DoesNotContain(v, text));
        using var json = JsonDocument.Parse(text);
        Assert.Equal(1, json.RootElement.GetProperty("catalogVersion").GetInt32());
        Assert.Equal("client_credentials", json.RootElement.GetProperty("oauthGrant").GetString());
        Assert.False(json.RootElement.GetProperty("configurationValid").GetBoolean());
        var templates = json.RootElement.GetProperty("templates").EnumerateArray().ToDictionary(t => t.GetProperty("id").GetString()!);
        Assert.Equal([ServiceNow, GitHub], templates.Where(t => t.Value.GetProperty("configured").GetBoolean()).Select(t => t.Key));
        var operation = Assert.Single(templates[GitHub].GetProperty("operations").EnumerateArray());
        Assert.Equal("""{"connector":"Code","operation":"CreateIssue"}""", operation.GetRawText());
        Assert.Equal("https://{instance}.service-now.com/api/now/table/incident", templates[ServiceNow].GetProperty("url").GetString());
        Assert.Equal("instance", Assert.Single(templates[ServiceNow].GetProperty("parameters").EnumerateArray()).GetProperty("name").GetString());
        Assert.All(templates.Values, t =>
        {
            using var schema = JsonDocument.Parse(t.GetProperty("parametersSchema").GetString()!);
            Assert.Equal(JsonValueKind.Object, schema.RootElement.ValueKind);
        });
        Assert.All(templates.Values, t => Assert.StartsWith("https://", t.GetProperty("documentation").GetString()));
    }
}
