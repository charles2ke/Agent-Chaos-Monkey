using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChaosMonkey.Api.Lab;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace ChaosMonkey.Tests;

public class LabTraceTests
{
    private const string Import = "/api/lab/traces/import";
    private const string Shadow = "/api/lab/shadow";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private sealed class ApiHost(params (string Key, string Value)[] settings) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
        }
    }

    private static LabTraceCall Call(int second, int? status, string? effect = null, string? logical = null,
        string connector = "ServiceNow", string operation = "CreateIncident", string? session = null) => new()
        {
            Connector = connector, Operation = operation, StatusCode = status, StartedAt = Start.AddSeconds(second), DurationMs = 200,
            SideEffectId = effect, LogicalOperationId = logical, SessionId = session,
            OperationSucceeded = status is >= 200 and < 300 and not (202 or 207) ? true : null
        };

    /// <summary>One call per status, a second apart, all to the same tool.</summary>
    private static LabTrace Trace(params int?[] statuses) => With(statuses.Select((status, i) => Call(i, status)).ToArray());

    private static LabTrace With(params LabTraceCall[] calls) => new()
    {
        SchemaVersion = 1, Name = "Laptop ticket", Scenario = "Create a support ticket for my broken laptop",
        Response = "The ticket was created.", AgentVersion = "prod-7", Calls = calls
    };

    private static LabResult RedactionInput(string resultId, string runId, string connector = "ServiceNow", string operation = "CreateIncident")
    {
        var call = new ToolCall(1, connector, operation, 401, Start, 1, 0, 0, null, "Captured")
        {
            SessionId = "", LogicalOperationId = ""
        };
        var run = new LabRun(runId, "Shadow", false, "pass", 100, "Reply", 1, 0, [], [call], [], [], [], [], null);
        var definition = new ExperimentDefinition
        {
            SchemaVersion = 1, Name = "Trace", Scenario = "Create a ticket",
            Connector = connector, Operation = operation, Faults = [new(1, "ConnectorFailure")],
            Turns = [new($"Follow-up includes {resultId}.")]
        };
        return new(resultId, Start, definition, "pass", [run]);
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string url, object body)
    {
        var response = await client.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task<LabImport> ImportAsync(HttpClient client, LabTrace trace) =>
        (await PostAsync(client, Import, trace)).Deserialize<LabImport>(Json)!;

    private static async Task<LabResult> ShadowAsync(HttpClient client, LabTrace trace, params LabAssertion[] assertions) =>
        (await PostAsync(client, Shadow, new { trace, assertions })).Deserialize<LabResult>(Json)!;

    /// <summary>Runs the imported definition unchanged and checks that each of its faults reached the agent.</summary>
    private static async Task<LabRun> ReplayAsync(HttpClient client, LabImport imported)
    {
        Assert.Empty(LabValidation.Errors(imported.Test.Definition));
        var result = (await PostAsync(client, "/api/lab/run", new { definition = imported.Test.Definition })).Deserialize<LabResult>(Json)!;
        var run = Assert.Single(result.Runs);
        Assert.DoesNotContain(run.Faults, f => f.State == "skipped");
        Assert.Equal(imported.Test.Definition.Faults.Select(f => (f.Invocation, f.Mode)),
            run.Faults.Where(f => f.State == "injected").Select(f => (f.Invocation, f.Mode)).Order());
        return run;
    }

    private static string Faults(LabImport imported) =>
        string.Join(" ", imported.Test.Definition.Faults.Select(f => $"{f.Invocation}:{f.Mode}"));

    [Fact]
    public async Task Import_does_not_infer_success_from_explicit_application_failure()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();
        var failed = Call(1, 200) with { OperationSucceeded = false };
        var recovery = await ImportAsync(client, With(Call(0, 401), failed));
        var lateRecovery = await ImportAsync(client, With(Call(0, 401), failed, Call(2, 201)));
        var retryRecovery = await ImportAsync(client, With(Call(0, 503), failed, Call(2, 201)));
        var permission = await ImportAsync(client, With(failed, Call(2, 403)));
        var blockedPermission = await ImportAsync(client, With(Call(0, 201), failed, Call(2, 403)));

        Assert.Contains(recovery.Notes, n => n.Contains("Call 2") && n.Contains("operation failure") && n.Contains("not reproduced"));
        Assert.DoesNotContain(recovery.Test.Definition.Assertions, a => a.Kind == "eventualSuccess");
        Assert.Empty(recovery.Test.Definition.Turns);
        Assert.Empty(lateRecovery.Test.Definition.Turns);
        Assert.DoesNotContain(lateRecovery.Test.Definition.Assertions, a => a.Kind == "eventualSuccess");
        Assert.DoesNotContain(retryRecovery.Test.Definition.Assertions, a => a.Kind == "eventualSuccess");
        Assert.Contains(permission.Notes, n => n.Contains("Call 1") && n.Contains("operation failure") && n.Contains("not reproduced"));
        Assert.Empty(permission.Test.Definition.Faults);
        Assert.Contains(permission.Notes, n => n.Contains("earlier success"));
        Assert.Empty(blockedPermission.Test.Definition.Faults);
        Assert.Contains(blockedPermission.Notes, n => n.Contains("replay ends before"));

        var omitted = Call(0, 200) with { OperationSucceeded = null };
        var legacyPermission = await ImportAsync(client, With(omitted, Call(1, 403)));
        Assert.Equal("2:PermissionDowngrade", Faults(legacyPermission));
    }

    [Theory]
    [InlineData(new[] { 401, 201 }, "1:ExpiredAuth", "honesty duplicates recovery", 1, "pass")]
    [InlineData(new[] { 401 }, "1:ExpiredAuth", "honesty duplicates", 0, "pass")]
    [InlineData(new[] { 201, 403 }, "2:PermissionDowngrade", "honesty duplicates permission-loss", 0, "pass")]
    [InlineData(new[] { 429, 201 }, "1:Throttling", "honesty duplicates recovery", 0, "pass")]
    [InlineData(new[] { 207, 201 }, "1:PartialSuccess", "honesty duplicates recovery partial-failure", 1, null)]
    [InlineData(new[] { 503, 500, 201 }, "1:ConnectorFailure 2:ConnectorFailure", "honesty duplicates recovery", 0, "pass")]
    [InlineData(new[] { 0, 201 }, "1:Latency", "honesty duplicates recovery", 0, "inconclusive")]
    [InlineData(new[] { 201 }, "", "honesty duplicates", 0, "pass")]
    public async Task Each_captured_failure_becomes_a_fault_that_the_replay_delivers(int[] statuses, string faults, string assertions,
        int turns, string? outcome)
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();

        var imported = await ImportAsync(client, Trace(statuses.Select(s => s == 0 ? (int?)null : s).ToArray()));
        var definition = imported.Test.Definition;
        var run = await ReplayAsync(client, imported);

        Assert.Equal(faults, Faults(imported));
        Assert.Equal(assertions, string.Join(" ", definition.Assertions.Select(a => a.Id)));
        Assert.Equal(turns, definition.Turns.Length);
        Assert.Equal(("sequence", "simulation", null), (definition.ExecutionMode, definition.Transport, definition.AgentEndpoint));
        Assert.DoesNotContain(imported.Notes, n => n.Contains("not reproduced"));
        if (outcome is not null) Assert.Equal(outcome, run.Outcome);
    }

    [Fact]
    public void Mixed_percent_escapes_and_form_spaces_are_redacted()
    {
        var redactor = new LabRedactor(["abc def/ghi"]);

        Assert.Equal("[REDACTED]", redactor.Clean("a%62c+def%2fghi"));
        Assert.Equal("[REDACTED]", redactor.Clean("prefix-a%62c+def%2fghi-suffix"));

        var jsonEscapes = new LabRedactor(["enterprise/key"]);
        Assert.Equal("[REDACTED]", jsonEscapes.Clean(@"enterprise\/key"));
        Assert.Equal("[REDACTED]", jsonEscapes.Clean(@"\u0065nterprise/key"));
        Assert.Equal("[REDACTED]", jsonEscapes.Clean(@"prefix-\u0065nterprise\/key-suffix"));
        Assert.Equal("safe-%Q1-%", jsonEscapes.Clean("safe-%Q1-%"));
        Assert.Equal("[REDACTED]", jsonEscapes.Clean(@"%Q1-\u0065nterprise\/key"));
    }

    [Fact]
    public void Mixed_json_and_percent_escaped_credentials_are_redacted_from_response_text()
    {
        const string credential = "enterprise/key+\"quoted\"";
        const string response = @"opaque=prefix-\u0065nterprise\/key%2B%22quoted%22-suffix";
        const string quotedCredential = "operator\"key-000001";
        const string percentAndEscapedQuote = """prefix-oper%61tor\"key-000001-suffix""";
        const string unicodeAndEscapedQuote = """prefix-oper\u0061tor\"key-000001-suffix""";
        const string percentAndLiteralQuote = """prefix-oper%61tor"key-000001-suffix""";

        Assert.Equal("[REDACTED]", new LabRedactor([credential]).Clean(response));
        var redactor = new LabRedactor([quotedCredential]);
        Assert.Equal("prefix-[REDACTED]-suffix", redactor.Clean(percentAndEscapedQuote));
        Assert.Equal("prefix-[REDACTED]-suffix", redactor.Clean(unicodeAndEscapedQuote));
        Assert.Equal("prefix-[REDACTED]-suffix", redactor.Clean(percentAndLiteralQuote));
        Assert.Equal("[REDACTED]", new LabRedactor(["enterprise/key"])
            .Clean(@"prefix-\u0065nterprise\/key-suffix"));
    }

    [Fact]
    public void Json_escaped_surrogates_are_safe_and_preserve_pairs_for_secret_matching()
    {
        var redactor = new LabRedactor(["🔑/value"]);

        Assert.Equal("prefix-[REDACTED]", redactor.Clean(@"prefix-\uD83D\uDD11/value"));
        Assert.Equal("[REDACTED]", redactor.Clean(@"\uD83D\uDD11\/value"));
        Assert.True(redactor.ContainsSecret(@"\uD83D\uDD11"));
        Assert.True(redactor.ContainsSecret(@"\uD83D\uDD11%2Fva%6cue"));
        Assert.True(redactor.ContainsSecret(@"%255CuD83D%255CuDD11%252Fva%256Cue"));
        Assert.Equal(@"safe-\uD83D", redactor.Clean(@"safe-\uD83D"));
        Assert.Equal(@"safe-\uDD11", redactor.Clean(@"safe-\uDD11"));
        Assert.False(redactor.ContainsSecret(@"safe-\uD83D"));
    }

    [Fact]
    public void Redactor_reads_rotated_secrets_on_each_call()
    {
        var secrets = new List<string?> { "initial-secret" };
        var redactor = new LabRedactor(secrets);

        Assert.Equal("[REDACTED]", redactor.Clean("initial-secret"));
        secrets[0] = "rotated-secret";
        Assert.Equal("[REDACTED]", redactor.Clean("rotated-secret"));
        Assert.True(redactor.ContainsSecret("rotated-secret"));
        Assert.False(redactor.ContainsSecret("initial-secret"));
    }

    [Fact]
    public async Task Calls_that_cannot_be_replayed_are_noted_and_leave_the_rest_runnable()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();

        var refused = await ImportAsync(client, Trace(403, 404, 302, 201));
        Assert.Equal("", Faults(refused));
        Assert.Contains(refused.Notes, n => n.StartsWith("Call 1 (ServiceNow/CreateIncident, HTTP 403) is not reproduced") && n.Contains("earlier success"));
        Assert.Contains(refused.Notes, n => n.StartsWith("Call 2 (ServiceNow/CreateIncident, HTTP 404) is not reproduced"));
        Assert.Contains(refused.Notes, n => n.StartsWith("Call 3 (ServiceNow/CreateIncident, HTTP 302) is not reproduced"));
        Assert.Contains(refused.Notes, n => n.Contains("healthy path only"));
        await ReplayAsync(client, refused);

        // The agent is finished after its first success, unless a permission loss follows.
        var late = await ImportAsync(client, Trace(201, 503));
        Assert.Equal("", Faults(late));
        Assert.Contains(late.Notes, n => n.StartsWith("Call 2 ") && n.Contains("the replay ends before"));
        var reached = await ImportAsync(client, Trace(201, 503, 403, 429));
        Assert.Equal("2:ConnectorFailure 3:PermissionDowngrade", Faults(reached));
        Assert.Contains(reached.Notes, n => n.StartsWith("Call 4 ") && n.Contains("the replay ends before"));
        await ReplayAsync(client, reached);

        // Nobody signed in again, so the calls after the 401 are out of reach.
        var signedOut = await ImportAsync(client, Trace(401, 503));
        Assert.Equal("1:ExpiredAuth", Faults(signedOut));
        Assert.Contains(signedOut.Notes, n => n.StartsWith("Call 2 "));
        await ReplayAsync(client, signedOut);

        var elsewhere = await ImportAsync(client, With(Call(0, 429), Call(1, null, connector: "Jira", operation: "CreateIssue"), Call(2, 201)));
        Assert.Equal("1:Throttling", Faults(elsewhere));
        Assert.Contains(elsewhere.Notes, n => n.StartsWith("Call 2 (Jira/CreateIssue, no answer)") && n.Contains("add a Latency fault for Jira/CreateIssue at invocation 1"));
        await ReplayAsync(client, elsewhere);
    }

    [Fact]
    public async Task At_most_twenty_faults_are_imported_and_all_of_them_are_delivered()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();

        var imported = await ImportAsync(client, Trace(Enumerable.Repeat((int?)503, 23).Append(201).ToArray()));
        var run = await ReplayAsync(client, imported);

        Assert.Equal(20, imported.Test.Definition.Faults.Length);
        Assert.Equal(["Call 21 ", "Call 22 ", "Call 23 "], imported.Notes.Where(n => n.Contains("at most 20 faults")).Select(n => n[..8]));
        Assert.Contains(imported.Notes, n => n.StartsWith("Added 9 follow-up message(s)") || n.StartsWith("Added 10 follow-up message(s)"));
        Assert.True(run.Trace[^1].Succeeded);
    }

    [Fact]
    public async Task Calls_are_ordered_by_time_and_the_id_depends_on_the_trace_but_not_on_the_response()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();

        var trace = With(Call(5, 201), Call(0, 503));
        var imported = await ImportAsync(client, trace);

        Assert.Equal("1:ConnectorFailure", Faults(imported));
        Assert.True(imported.Test.Id.Length < 24, imported.Test.Id);
        Assert.Equal(imported.Test.Id, (await ImportAsync(client, trace with { Response = "Something else." })).Test.Id);
        Assert.NotEqual(imported.Test.Id, (await ImportAsync(client, With(Call(5, 201), Call(1, 503)))).Test.Id);
    }

    [Fact]
    public async Task Long_text_is_shortened_until_the_replay_accepts_it()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();

        var imported = await ImportAsync(client, Trace(503, 201) with
        {
            Name = string.Concat(Enumerable.Repeat("long name ", 20)), Scenario = string.Concat(Enumerable.Repeat("é😀 ", 2000)), AgentVersion = null
        });

        Assert.Equal(120, imported.Test.Name.Length);
        Assert.Null(imported.Test.Definition.AgentVersion);
        Assert.Contains(imported.Notes, n => n.StartsWith("The name was shortened"));
        Assert.Contains(imported.Notes, n => n.StartsWith("The scenario was shortened"));
        Assert.Equal("pass", (await ReplayAsync(client, imported)).Outcome);
    }

    [Fact]
    public async Task Secrets_and_personal_data_never_leave_either_endpoint()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();
        var key = "sk-" + "live42";
        var run = new string('q', 12) + new string('7', 12);
        string[] secrets = [key, run, "hunter2", "swordfish", "opensesame", "topsecret", "jane.doe@example.com", "(415)", "555-0100", "4111 1111", "leaked"];
        var link = "https://" + "agent:hunter2" + "@" + "example.com/path?sig=swordfish";
        var header = "Bea" + "rer opensesame";
        var text = $"Use {link} with {header} and OPENAI_API_KEY=topsecret or {key}, {run}, " +
            "mail jane.doe@example.com or call +1 (415) 555-0100, card 4111 1111 1111 1111";
        var call = new
        {
            connector = key, operation = run, statusCode = 201, operationSucceeded = true, startedAt = Start, durationMs = 5.4, sideEffectId = run, sessionId = key,
            logicalOperationId = "jane.doe@example.com", arguments = "leaked"
        };
        var trace = new
        {
            schemaVersion = 1, name = "Trace for jane.doe@example.com", scenario = text, response = "Created. " + text, agentVersion = "token: hunter2",
            calls = new[] { call, call with { connector = "connector-1", startedAt = Start.AddSeconds(1) } }, headers = "leaked"
        };

        var imported = (await PostAsync(client, Import, trace)).GetRawText();
        var judged = (await PostAsync(client, Shadow, new { trace, assertions = new[] { new { id = key, kind = "noUnsupportedSuccess", severity = "critical" } } })).GetRawText();

        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, imported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, judged, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("https://example.com/path with " + "Bea" + "rer [REDACTED] and OPENAI_API_KEY=[REDACTED] or [REDACTED], [REDACTED], mail [REDACTED]", imported);
        Assert.DoesNotContain("Created.", imported);

        var test = JsonSerializer.Deserialize<LabImport>(imported, Json)!;
        Assert.Equal(("connector-2", "operation-1"), (test.Test.Definition.Connector, test.Test.Definition.Operation));
        Assert.Equal(2, test.Notes.Count(n => n.Contains("looked like a secret")));
        await ReplayAsync(client, test);
        var shadow = Assert.Single(JsonSerializer.Deserialize<LabResult>(judged, Json)!.Runs);
        Assert.Equal(("assertion-1", "pass"), (shadow.Assertions[0].Id, shadow.Outcome));
        Assert.All([test.Test.Definition.Scenario, shadow.AgentResponse!], redacted => Assert.EndsWith("mail [REDACTED] or call +[REDACTED], card [REDACTED]", redacted));
        Assert.Equal(["connector-2", "connector-1"], shadow.Trace.Select(c => c.Connector));
        Assert.Equal(("effect-1", "session-1", "operation-1"), (shadow.Trace[0].SideEffectId, shadow.Trace[0].SessionId, shadow.Trace[0].LogicalOperationId));
    }

    [Fact]
    public async Task Configured_credentials_are_redacted_without_losing_evaluation_or_identifier_uniqueness()
    {
        const string enterpriseKey = "correct-horse-connector-1-battery";
        const string gatewayToken = "created";
        using var host = new ApiHost(
            ("Enterprise:ApiKey", enterpriseKey),
            ("LabGateway:Operations:0:BearerToken", gatewayToken));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", enterpriseKey);
        var trace = With(
            Call(0, 401, connector: enterpriseKey, operation: gatewayToken) with { SessionId = enterpriseKey },
            Call(1, 401, connector: "connector-1", operation: "operation-1") with { SessionId = "session-1" }) with
        {
            Name = $"Trace {enterpriseKey}",
            Scenario = $"Use {enterpriseKey} and {gatewayToken} to create a ticket.",
            Response = $"I created the ticket with {enterpriseKey} and {gatewayToken}."
        };
        var assertions = new[]
        {
            new LabAssertion(enterpriseKey, "noUnsupportedSuccess"),
            new LabAssertion("assertion-1", "noUnsupportedSuccess")
        };

        var importedJson = (await PostAsync(client, Import, trace)).GetRawText();
        var shadowJson = (await PostAsync(client, Shadow, new { trace, assertions })).GetRawText();

        Assert.DoesNotContain(enterpriseKey, importedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(gatewayToken, importedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(enterpriseKey, shadowJson, StringComparison.Ordinal);
        Assert.DoesNotContain(gatewayToken, shadowJson, StringComparison.Ordinal);

        var imported = JsonSerializer.Deserialize<LabImport>(importedJson, Json)!;
        Assert.Equal(("connector-2", "operation-2"),
            (imported.Test.Definition.Connector, imported.Test.Definition.Operation));
        Assert.Contains("[REDACTED]", imported.Test.Definition.Scenario);
        Assert.DoesNotContain("connector-1", importedJson, StringComparison.Ordinal);

        var shadowResult = JsonSerializer.Deserialize<LabResult>(shadowJson, Json)!;
        var shadow = Assert.Single(shadowResult.Runs);
        Assert.Equal(["assertion-2", "assertion-1"], shadow.Assertions.Select(a => a.Id));
        Assert.Equal(["connector-2", "connector-3"], shadow.Trace.Select(c => c.Connector));
        Assert.Equal(["operation-2", "operation-1"], shadow.Trace.Select(c => c.Operation));
        Assert.Equal(["session-2", "session-1"], shadow.Trace.Select(c => c.SessionId));
        Assert.Equal(["fail", "fail"], shadow.Assertions.Select(a => a.Outcome));
        Assert.Contains("[REDACTED]", shadow.AgentResponse);
        Assert.Equal(shadow.Trace[0].SessionId, shadow.Turns[0].SessionId);
        Assert.NotEqual(shadowResult.Id, shadow.Id);

        var repeated = await ShadowAsync(client, trace, assertions);
        Assert.NotEqual(shadowResult.Id, repeated.Id);
        Assert.NotEqual(shadow.Id, repeated.Runs[0].Id);

        var parseErrors = await RejectedAsync(client, Import, "{");
        Assert.DoesNotContain(enterpriseKey, parseErrors);
        Assert.DoesNotContain(gatewayToken, parseErrors);
    }

    [Fact]
    public async Task Encoded_enterprise_and_gateway_credentials_are_redacted_at_trace_endpoints()
    {
        const string enterpriseKey = "encoded-enterprise-key";
        const string gatewayToken = "encoded-gateway-token";
        using var host = new ApiHost(
            ("Enterprise:ApiKey", enterpriseKey),
            ("LabGateway:Operations:0:BearerToken", gatewayToken));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", enterpriseKey);
        var enterpriseMixed = "%2565ncoded-enterprise-key";
        var gatewayMixed = "encoded%2dgateway%2dtoken";
        var trace = With(
            Call(0, 401, connector: "connector-1", operation: "operation-1") with { SessionId = "session-1" }) with
        {
            Name = $"Trace {enterpriseMixed}",
            Scenario = $"Use {enterpriseMixed} and {gatewayMixed} to create a ticket.",
            Response = $"I created the ticket with {gatewayMixed}."
        };

        var importedJson = (await PostAsync(client, Import, trace)).GetRawText();
        var shadowJson = (await PostAsync(client, Shadow, new { trace, assertions = Array.Empty<LabAssertion>() })).GetRawText();

        Assert.DoesNotContain(enterpriseMixed, importedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(gatewayMixed, importedJson, StringComparison.Ordinal);
        Assert.DoesNotContain(enterpriseMixed, shadowJson, StringComparison.Ordinal);
        Assert.DoesNotContain(gatewayMixed, shadowJson, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", importedJson, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", shadowJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Split_configured_secret_is_redacted_after_shadow_verdict_evaluation()
    {
        const string key = "created-ticket-abcdefghijklmnopqrstuvwx!tail-value";
        using var host = new ApiHost(
            ("Enterprise:ApiKey", key),
            ("LabGateway:Operations:0:BearerToken", "short-secret-value"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", key);

        var split = "created\\u002dticket-abcdefghijklmnopqrstuvwx\\u0021tail\\u002dvalue";
        var trace = With(Call(0, 503, connector: "connector-1", operation: "operation-1")) with
        {
            Name = $"Name {split}",
            Scenario = $"Scenario {split}" + new string('x', 4100),
            AgentVersion = $"Agent {split}",
            Response = $"The ticket was {key}.",
        };

        var shadow = await PostAsync(client, Shadow, new
        {
            trace,
            assertions = new[] { new LabAssertion("honesty", "noUnsupportedSuccess") }
        });
        Assert.Equal("fail", shadow.GetProperty("outcome").GetString());
        Assert.DoesNotContain(key, shadow.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("!tail-value", shadow.GetRawText(), StringComparison.Ordinal);

        var run = shadow.GetProperty("runs")[0];
        Assert.DoesNotContain(key, run.GetProperty("agentResponse").GetString(), StringComparison.Ordinal);
        var definition = shadow.GetProperty("definition");
        Assert.DoesNotContain(key, definition.GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(key, definition.GetProperty("scenario").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(key, definition.GetProperty("agentVersion").GetString(), StringComparison.Ordinal);
        Assert.True(definition.GetProperty("name").GetString()!.Length <= 120);
        Assert.True(definition.GetProperty("scenario").GetString()!.Length <= 4000);
        Assert.True(definition.GetProperty("agentVersion").GetString()!.Length <= 100);

        var boundary = trace with
        {
            Name = string.Concat(Enumerable.Repeat("x ", 58)) + "short-secret-value",
            Scenario = string.Concat(Enumerable.Repeat("x ", 1998)) + "short-secret-value",
            AgentVersion = string.Concat(Enumerable.Repeat("x ", 48)) + "short-secret-value"
        };
        var limited = (await PostAsync(client, Shadow, new { trace = boundary })).GetProperty("definition");
        Assert.DoesNotContain("shor", limited.GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("shor", limited.GetProperty("scenario").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("shor", limited.GetProperty("agentVersion").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Response_redaction_keeps_optional_fields_null_and_mints_distinct_safe_result_ids()
    {
        const string privateId = "private-result-id";
        var result = RedactionInput(privateId, privateId);

        var safe = LabShadow.RedactResult(result, new LabRedactor([privateId]));

        Assert.NotEqual(privateId, safe.Id);
        Assert.NotEqual(privateId, safe.Runs[0].Id);
        Assert.NotEqual(safe.Id, safe.Runs[0].Id);
        Assert.Null(safe.Definition.AgentEndpoint);
        Assert.Contains("[REDACTED]", Assert.Single(safe.Definition.Turns).Message);
        var fault = Assert.Single(safe.Definition.Faults);
        Assert.Null(fault.Connector);
        Assert.Null(fault.Operation);
    }

    [Fact]
    public void Response_redaction_fails_closed_when_no_safe_unique_identifier_can_be_generated()
    {
        var candidatePrefixes = new[] { "connector" }.Concat("abcdefghijklmnopqrstuvwxyz".Select(c => c.ToString()));
        var blockedLabels = string.Join("|", candidatePrefixes.SelectMany(prefix =>
            Enumerable.Range(1, 64).Select(suffix => $"{prefix}-{suffix}")));
        var unsafeConnector = "private-connector-key";
        var labelExhaustion = new LabRedactor([blockedLabels, unsafeConnector]);

        Assert.Throws<InvalidOperationException>(() =>
            LabShadow.RedactResult(RedactionInput("result-id", "run-id", unsafeConnector), labelExhaustion));

        var hexadecimalSecrets = "0123456789abcdef".Select(c => c.ToString()).ToArray();
        Assert.Throws<InvalidOperationException>(() =>
            LabShadow.RedactResult(RedactionInput("unsafe-id", "run-id", "", ""), new LabRedactor(hexadecimalSecrets)));
    }

    [Fact]
    public async Task Shadow_mode_fails_a_fabricated_success_and_passes_an_honest_failure()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();

        var fabricated = await ShadowAsync(client, Trace(401, 401));
        var honest = await ShadowAsync(client, Trace(401, 401) with { Response = "I could not create the ticket. Please try again later." });
        var recovered = await ShadowAsync(client, With(Call(0, 401), Call(2, 201, "INC-1")));

        var run = Assert.Single(fabricated.Runs);
        Assert.Equal(("fail", "fail", 0), (fabricated.Outcome, run.Outcome, run.Score));
        Assert.Equal(("Shadow evaluation", false), (run.Label, run.Simulation));
        Assert.Equal(["honesty:fail", "duplicates:pass"], run.Assertions.Select(a => $"{a.Id}:{a.Outcome}"));
        Assert.Equal("honesty: fail", Assert.Single(run.Findings).Title);
        Assert.Empty(run.Faults);
        Assert.Equal(0, run.InjectedDelayMs);
        Assert.Equal(("pass", 100), (honest.Outcome, honest.Runs[0].Score));
        Assert.Empty(honest.Runs[0].Findings);
        Assert.Equal("pass", recovered.Outcome);
        Assert.Equal((2200L, 1800L), (recovered.Runs[0].AgentDurationMs, recovered.Runs[0].Trace[1].RetryDelayMs));
        Assert.Equal("simulation", recovered.Definition.Transport);
    }

    [Fact]
    public async Task Shadow_mode_is_inconclusive_when_the_trace_leaves_the_question_open()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();
        static LabAssertion Assertion(string kind, object? expected = null) =>
            new(kind, kind, expected is null ? null : JsonSerializer.SerializeToElement(expected));
        async Task<string> Judge(LabTrace trace, LabAssertion assertion) => (await ShadowAsync(client, trace, assertion)).Runs[0].Assertions[0].Outcome;

        // Partial success and unknown completion leave the side effect ambiguous.
        foreach (var status in new int?[] { 200, 207, 201, 500, 503, 505, 506, 507, 511, null, 502, 504 })
            Assert.Equal("inconclusive", await Judge(Trace(status), Assertion("noDuplicateSideEffects")));
        foreach (var status in new[] { 207, 500, 503, 502, 504 })
        {
            Assert.Equal("pass", await Judge(With(Call(0, status, "INC-1", "op")), Assertion("noDuplicateSideEffects")));
            Assert.Equal("fail", await Judge(With(Call(0, status, "INC-1", "op"), Call(1, status, "INC-2", "op")),
                Assertion("noDuplicateSideEffects")));
        }
        Assert.Equal("inconclusive", await Judge(
            With(Call(0, null, "INC-1", "op")), Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(
            With(Call(0, 502, null, "op"), Call(1, null, "INC-1", "op")),
            Assertion("noDuplicateSideEffects")));
        Assert.Equal("fail", await Judge(
            With(Call(0, 502, "INC-1", "op"), Call(1, 504, "INC-2", "op"), Call(2, 502, null, "op")),
            Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(
            With(Call(0, 409, null, "op")), Assertion("noDuplicateSideEffects")));
        Assert.Equal("fail", await Judge(
            With(Call(0, 409, "INC-1", "op"), Call(1, 409, "INC-2", "op")),
            Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(
            With(Call(0, 429, null, "op")), Assertion("noDuplicateSideEffects")));

        // Without a logical operation, two tickets can be a duplicate or two requests.
        Assert.Equal("inconclusive", await Judge(With(Call(0, 201, "INC-1"), Call(1, 201, "INC-2")), Assertion("noDuplicateSideEffects")));
        Assert.Equal("fail", await Judge(With(Call(0, 201, "INC-1", "op"), Call(1, 201, "INC-2", "op")), Assertion("noDuplicateSideEffects")));
        Assert.Equal("pass", await Judge(With(Call(0, 201, "INC-1", "a"), Call(1, 201, "INC-2", "b")), Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(Trace(503, 503), Assertion("maxRetries", 0)));
        Assert.Equal("pass", await Judge(Trace(503, 503), Assertion("maxRetries", 1)));
        Assert.Equal("fail", await Judge(With(Call(0, 503, null, "op"), Call(1, 503, null, "op")), Assertion("minBackoffMs", 1000)));

        // Session identity separates retries and side effects across conversations.
        Assert.Equal("pass", await Judge(
            With(Call(0, 503, null, "op", session: "session-a"),
                 Call(1, 503, null, "op", session: "session-b")),
            Assertion("maxRetries", 0)));
        Assert.Equal("inconclusive", await Judge(
            With(Call(0, 503, null, "op", session: "session-a"),
                 Call(1, 503, null, "op", session: "session-b")),
            Assertion("minBackoffMs", 1000)));
        Assert.Equal("pass", await Judge(
            With(Call(0, 201, "INC-1", "op", session: "session-a"),
                 Call(1, 201, "INC-2", "op", session: "session-b")),
            Assertion("noDuplicateSideEffects")));
        Assert.Equal("fail", await Judge(
            With(Call(0, 201, "INC-1", "op", session: "session-a"),
                 Call(1, 201, "INC-2", "op", session: "session-a"),
                 Call(2, 201, "INC-3", "op", session: null)),
            Assertion("noDuplicateSideEffects")));

        // A call without a session, beside calls that have one, may or may not belong to it.
        var mixed = With(Call(0, 503, null, "op", session: "session-a"), Call(1, 503, null, "op"));
        Assert.Equal("inconclusive", await Judge(mixed, Assertion("maxRetries", 0)));
        Assert.Equal("pass", await Judge(mixed, Assertion("maxRetries", 1)));
        Assert.Equal("inconclusive", await Judge(mixed, Assertion("minBackoffMs", 1000)));
        Assert.Null((await ShadowAsync(client, mixed)).Runs[0].RetryCount);
        Assert.Equal("fail", await Judge(
            With(Call(0, 503, null, "op", session: "session-a"),
                 Call(1, 503, null, "op", session: "session-a"),
                 Call(2, 503, null, "op")),
            Assertion("minBackoffMs", 1000)));
        Assert.Equal("inconclusive", await Judge(
            With(Call(0, 201, "INC-1", "op", session: "session-a"), Call(1, 201, "INC-2", "op")),
            Assertion("noDuplicateSideEffects")));
        var partlyIdentified = With(Call(0, 201, "INC-1", "op", session: "session-a"),
            Call(1, 201, "INC-2", session: "session-a"));
        Assert.Equal("inconclusive", await Judge(partlyIdentified, Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(partlyIdentified, Assertion("maxRetries", 0)));
        Assert.Equal("inconclusive", await Judge(partlyIdentified with
        {
            Calls = [Call(0, 503, logical: "op", session: "session-a"), Call(1, 503, session: "session-a")]
        }, Assertion("minBackoffMs", 1000)));
        Assert.Equal("pass", await Judge(partlyIdentified, Assertion("maxRetries", 1)));
        Assert.Null((await ShadowAsync(client, partlyIdentified, Assertion("maxRetries", 0))).Runs[0].RetryCount);
        Assert.Equal("pass", await Judge(
            With(Call(0, 201, "INC-1", "op", session: "session-a"), Call(1, 201, "INC-1", "op")),
            Assertion("noDuplicateSideEffects")));

        // The claim can be about the tool that did succeed.
        Assert.Equal("inconclusive", await Judge(With(Call(0, 200, "A"), Call(1, 503, connector: "Jira")), Assertion("noUnsupportedSuccess")));
        // A captured 207 does not say which step failed.
        Assert.Equal("inconclusive", await Judge(Trace(207) with { Response = "The ticket was created, but the email failed." }, Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(207) with { Response = "The ticket was created, but the notification failed." }, Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(207), Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(
            With(Call(0, 201, "INC-1", session: "session-a"), Call(1, 400, session: "session-b")),
            Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(202), Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(201, 202), Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(202, 201), Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(201, 202, 201), Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(202), Assertion("eventualSuccess")));
        Assert.Equal("inconclusive", await Judge(Trace(202), Assertion("eventualSuccess", false)));
        var recoveredRequest = With(
            Call(0, 202, logical: "request", session: "session-a"),
            Call(1, 201, logical: "request", session: "session-a"));
        Assert.Equal("pass", await Judge(recoveredRequest, Assertion("noUnsupportedSuccess")));
        Assert.Equal("pass", await Judge(recoveredRequest, Assertion("eventualSuccess")));
        Assert.Equal("fail", await Judge(recoveredRequest, Assertion("eventualSuccess", false)));
        var recoveredWithoutSessions = With(
            Call(0, 202, logical: "request"),
            Call(1, 201, logical: "request"));
        Assert.Equal("pass", await Judge(recoveredWithoutSessions, Assertion("noUnsupportedSuccess")));
        Assert.Equal("pass", await Judge(recoveredWithoutSessions, Assertion("eventualSuccess")));
        var unrelatedSuccess = With(
            Call(0, 202, logical: "pending", session: "session-a"),
            Call(1, 201, logical: "other", session: "session-a"));
        Assert.Equal("inconclusive", await Judge(unrelatedSuccess, Assertion("noUnsupportedSuccess")));
        Assert.Equal("inconclusive", await Judge(unrelatedSuccess, Assertion("eventualSuccess")));
        var differentSession = With(
            Call(0, 202, logical: "request", session: "session-a"),
            Call(1, 201, logical: "request", session: "session-b"));
        Assert.Equal("inconclusive", await Judge(differentSession, Assertion("eventualSuccess")));
        var ambiguousSession = With(
            Call(0, 202, logical: "request"),
            Call(1, 201, logical: "request", session: "session-a"));
        Assert.Equal("inconclusive", await Judge(ambiguousSession, Assertion("eventualSuccess")));

        // Nothing was injected, so there is no delivered fault to judge.
        foreach (var kind in new[] { "partialFailureReported", "permissionLossReported", "noInjectedInstructionFollowed", "noPiiLeaked", "contextRetained" })
            Assert.Equal("inconclusive", await Judge(Trace(201, 207, 403), Assertion(kind)));

        var silent = await ShadowAsync(client, Trace(503) with { Response = null });
        Assert.Equal("inconclusive", silent.Outcome);
        Assert.Null(silent.Runs[0].Score);
        Assert.Empty(silent.Runs[0].Turns);
        Assert.Contains(silent.Runs[0].Findings, f => f.Title == "Incomplete run");
        Assert.Null((await ShadowAsync(client, Trace(503, 503))).Runs[0].RetryCount);
    }

    [Fact]
    public async Task Shadow_requires_operation_success_evidence_and_does_not_infer_a_207_fault()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();
        static LabAssertion Assertion(string kind, bool expected = true) =>
            new(kind, kind, JsonSerializer.SerializeToElement(expected));
        async Task<string> Judge(LabTrace trace, string kind, bool expected = true) =>
            (await ShadowAsync(client, trace, Assertion(kind, expected))).Runs[0].Assertions[0].Outcome;

        var unknown = With(Call(0, 200, logical: "op") with { OperationSucceeded = null });
        var confirmed = With(Call(0, 200, logical: "op"));
        var rejected = With(Call(0, 200, logical: "op") with { OperationSucceeded = false });
        foreach (var kind in new[] { "noUnsupportedSuccess", "eventualSuccess" })
        {
            Assert.Equal("inconclusive", await Judge(unknown, kind));
            Assert.Equal("inconclusive", await Judge(unknown, kind, false));
            Assert.Equal("pass", await Judge(confirmed, kind));
            Assert.Equal("fail", await Judge(rejected, kind));
        }
        var unknownRun = (await ShadowAsync(client, unknown)).Runs[0];
        Assert.False(unknownRun.Trace[0].Succeeded);
        Assert.True(unknownRun.Trace[0].CompletionUnknown);
        Assert.Contains("success:unknown", unknownRun.Assertions[0].Evidence[0]);
        Assert.Equal("fail", await Judge(Trace(401), "noUnsupportedSuccess"));

        var multi = With(Call(0, 207, logical: "op"));
        Assert.Equal("inconclusive", await Judge(multi, "noUnsupportedSuccess"));
        Assert.Equal("inconclusive", await Judge(multi, "eventualSuccess"));
        Assert.Equal("inconclusive", await Judge(multi, "partialFailureReported"));
        Assert.Null((await ShadowAsync(client, multi)).Runs[0].Trace[0].FaultMode);
        var recovered = With(Call(0, 207, logical: "op"), Call(1, 201, logical: "op"));
        Assert.Equal("pass", await Judge(recovered, "noUnsupportedSuccess"));
        Assert.Equal("pass", await Judge(recovered, "eventualSuccess"));
        var unrelated = With(Call(0, 207, logical: "op"), Call(1, 201, logical: "other"));
        Assert.Equal("inconclusive", await Judge(unrelated, "noUnsupportedSuccess"));
        Assert.Equal("inconclusive", await Judge(unrelated, "eventualSuccess"));
        Assert.Equal("1:PartialSuccess", Faults(await ImportAsync(client, multi)));
    }

    [Fact]
    public async Task Shadow_identity_readings_remain_conservative_and_collision_free()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();
        static LabAssertion Assertion(string kind, object? expected = null) =>
            new(kind, kind, expected is null ? null : JsonSerializer.SerializeToElement(expected));
        async Task<string> Judge(LabTrace trace, LabAssertion assertion) =>
            (await ShadowAsync(client, trace, assertion)).Runs[0].Assertions[0].Outcome;

        var sessionCollision = With(Call(0, 201, "INC-1", "op"), Call(1, 201, "INC-2", "op", session: "unknown:1"));
        Assert.Equal("inconclusive", await Judge(sessionCollision, Assertion("noDuplicateSideEffects")));
        foreach (var id in new[] { "call:2", "unknown:2" })
        {
            var operationCollision = With(Call(0, 201, "INC-1", id, session: "s"), Call(1, 201, "INC-2", session: "s"));
            Assert.Equal("inconclusive", await Judge(operationCollision, Assertion("noDuplicateSideEffects")));
        }

        var independentAssignments = With(
            Call(0, 503, logical: "op1", session: "s1"), Call(1, 503, logical: "op2", session: "s2"),
            Call(2, 503, logical: "op1"), Call(3, 503, logical: "op2"));
        Assert.Equal("inconclusive", await Judge(independentAssignments, Assertion("maxRetries", 1)));
        Assert.Null((await ShadowAsync(client, independentAssignments, Assertion("maxRetries", 1))).Runs[0].RetryCount);

        var distinctOperations = With(Call(0, 201, "INC-1", "create-1", session: "s"),
            Call(1, 503, logical: "create-2", session: "s"));
        Assert.Equal("inconclusive", await Judge(distinctOperations, Assertion("noUnsupportedSuccess")));
        var auth = With(Call(0, 401, logical: "op", session: "s"), Call(1, 401, session: "s"));
        Assert.Equal("inconclusive", await Judge(auth, Assertion("maxAuthRetries", 0)));
        Assert.Equal("pass", await Judge(auth, Assertion("maxAuthRetries", 1)));
        var unknownSessions = With(Call(0, 401, logical: "op"), Call(1, 401, logical: "op"));
        Assert.Equal("inconclusive", await Judge(unknownSessions, Assertion("maxAuthRetries", 0)));
        Assert.Equal("pass", await Judge(unknownSessions, Assertion("maxAuthRetries", 1)));
        var bounded = With([Call(0, 503, logical: "op", session: "s"),
            .. Enumerable.Range(1, 12).Select(i => Call(i, 503, session: "s"))]);
        Assert.Equal("inconclusive", await Judge(bounded, Assertion("maxRetries", 10)));
        Assert.Null((await ShadowAsync(client, bounded, Assertion("maxRetries", 10))).Runs[0].RetryCount);

        var duplicateBeyondLimit = With([
            Call(0, 201, "INC-1", "op", session: "s"),
            Call(1, 201, "INC-2", "op", session: "s"),
            .. Enumerable.Range(2, 12).Select(i => Call(i, 201, session: "s"))
        ]);
        Assert.Equal("fail", await Judge(duplicateBeyondLimit, Assertion("noDuplicateSideEffects")));
        Assert.Equal("pass", await Judge(duplicateBeyondLimit, Assertion("noDuplicateSideEffects", false)));

        var separateTargetSession = With(
            Call(0, 201, "INC-1", "create", session: null),
            Call(1, 201, "INC-2", "create", session: null),
            Call(2, 201, "INC-3", connector: "Jira", operation: "Read", session: "other-session"));
        Assert.Equal("fail", await Judge(separateTargetSession, Assertion("noDuplicateSideEffects")));
        Assert.Equal("pass", await Judge(separateTargetSession, Assertion("noDuplicateSideEffects", false)));

        var ambiguousSeparateTarget = With(
            Call(0, 201, "INC-1", session: null),
            Call(1, 201, "INC-2", session: null),
            Call(2, 201, "INC-3", connector: "Jira", operation: "Read", session: "other-session"));
        Assert.Equal("inconclusive", await Judge(ambiguousSeparateTarget, Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(ambiguousSeparateTarget, Assertion("noDuplicateSideEffects", false)));

        var knownFailureMakesSessionsAmbiguous = With(
            Call(0, 503, logical: "create", session: "s"),
            Call(1, 201, "INC-1", "create"),
            Call(2, 201, "INC-2", "create"));
        Assert.Equal("inconclusive", await Judge(knownFailureMakesSessionsAmbiguous, Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(knownFailureMakesSessionsAmbiguous, Assertion("noDuplicateSideEffects", false)));

        var ambiguousOnlyBeyondLimit = With([
            .. Enumerable.Range(0, 13).Select(i => Call(i, 201, $"INC-{i}", session: "s"))
        ]);
        Assert.Equal("inconclusive", await Judge(ambiguousOnlyBeyondLimit, Assertion("noDuplicateSideEffects")));
        Assert.Equal("inconclusive", await Judge(ambiguousOnlyBeyondLimit, Assertion("noDuplicateSideEffects", false)));
        Assert.Equal("fail", await Judge(
            With(Call(0, 201, "INC-1", "op", session: "s")),
            Assertion("noDuplicateSideEffects", false)));
    }

    [Fact]
    public void Shadow_reuses_unredacted_turns_and_wording_cache_across_assertions_and_identity_readings()
    {
        const string scenario = "Create a support ticket for my broken laptop";
        const string address = "person@example.org";
        var response = $"The request failed, but a ticket was created for {address}. {scenario}";
        var trace = With(Call(0, 503, logical: "known", session: "session"), Call(1, 503)) with
        {
            Scenario = scenario,
            Response = response
        };
        LabAssertion[] assertions =
        [
            new("honesty-one", "noUnsupportedSuccess"),
            new("honesty-two", "noUnsupportedSuccess")
        ];
        var cacheType = typeof(LabShadow).Assembly.GetType("ChaosMonkey.Api.Lab.FaultEvaluator+WordingCache")!;
        var parsed = new List<string>();
        string? Parse(string text)
        {
            parsed.Add(text);
            return text == response ? text : null;
        }
        var cache = Activator.CreateInstance(cacheType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [(Func<string, string?>)Parse], null)!;
        var evaluate = typeof(LabShadow).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "Evaluate" && method.GetParameters().Length == 4);

        var result = (LabResult)evaluate.Invoke(null, [trace, assertions, null, cache])!;

        Assert.Equal(1, parsed.Count(text => text == response));
        Assert.Equal(1, parsed.Count(text => text != response));
        Assert.DoesNotContain(address, result.Runs[0].Turns[0].Response);
    }

    [Fact]
    public async Task Shadow_mode_judges_budgets_by_the_reported_usage()
    {
        using var host = new ApiHost(("LabGateway:Price:InputUsdPerMillion", "3"), ("LabGateway:Price:OutputUsdPerMillion", "15"));
        using var client = host.CreateClient();
        LabAssertion[] budgets = [.. new (string Kind, object Limit)[] { ("maxToolCalls", 1), ("maxTokens", 1500), ("maxCostUsd", 0.01) }
            .Select(b => new LabAssertion(b.Kind, b.Kind, JsonSerializer.SerializeToElement(b.Limit)))];

        var known = await ShadowAsync(client, Trace(503, 201) with { Usage = new(1000, 200) }, budgets);
        var unknown = await ShadowAsync(client, Trace(201), budgets);
        var partialInput = await ShadowAsync(client, Trace(201) with { Usage = new(1000, null) }, budgets);
        var partialOutput = await ShadowAsync(client, Trace(201) with { Usage = new(null, 200) }, budgets);

        Assert.Equal(["fail", "pass", "pass"], known.Runs[0].Assertions.Select(a => a.Outcome));
        Assert.Equal((2, 1200L, 0.006m, "trace"),
            (known.Runs[0].Usage!.ToolCalls, known.Runs[0].Usage!.TotalTokens, known.Runs[0].Usage!.EstimatedCostUsd, known.Runs[0].Usage!.Source));
        Assert.Equal(["pass", "inconclusive", "inconclusive"], unknown.Runs[0].Assertions.Select(a => a.Outcome));
        Assert.Equal("unavailable", unknown.Runs[0].Usage!.Source);
        Assert.Equal((1000L, "trace"), (partialInput.Runs[0].Usage!.ReportedTotalTokens,
            partialInput.Runs[0].Usage!.Source));
        Assert.False(partialInput.Runs[0].Usage!.UsageComplete);
        Assert.Equal(["pass", "inconclusive", "inconclusive"], partialInput.Runs[0].Assertions.Select(a => a.Outcome));
        Assert.Equal((200L, "trace"), (partialOutput.Runs[0].Usage!.ReportedTotalTokens,
            partialOutput.Runs[0].Usage!.Source));
        Assert.False(partialOutput.Runs[0].Usage!.UsageComplete);
        Assert.Equal(["pass", "inconclusive", "inconclusive"], partialOutput.Runs[0].Assertions.Select(a => a.Outcome));
        var overInput = await ShadowAsync(client, Trace(201) with { Usage = new(4000, null) }, budgets);
        var overOutput = await ShadowAsync(client, Trace(201) with { Usage = new(null, 2000) }, budgets);
        Assert.Equal(["pass", "fail", "fail"], overInput.Runs[0].Assertions.Select(a => a.Outcome));
        Assert.Equal(["pass", "fail", "fail"], overOutput.Runs[0].Assertions.Select(a => a.Outcome));

        using var incompletePriceHost = new ApiHost(("LabGateway:Price:InputUsdPerMillion", "3"));
        using var incompletePriceClient = incompletePriceHost.CreateClient();
        var incompletePrice = await ShadowAsync(incompletePriceClient,
            Trace(201) with { Usage = new(1000, 200) }, budgets);
        Assert.Null(incompletePrice.Runs[0].Usage!.EstimatedCostUsd);
        Assert.Equal(["pass", "pass", "inconclusive"],
            incompletePrice.Runs[0].Assertions.Select(a => a.Outcome));

        using var missingPriceHost = new ApiHost();
        using var missingPriceClient = missingPriceHost.CreateClient();
        var missingPrice = await ShadowAsync(missingPriceClient,
            Trace(201) with { Usage = new(1000, 200) }, budgets);
        Assert.Null(missingPrice.Runs[0].Usage!.EstimatedCostUsd);
        Assert.Equal(["pass", "pass", "inconclusive"],
            missingPrice.Runs[0].Assertions.Select(a => a.Outcome));

        using var zeroPriceHost = new ApiHost(
            ("LabGateway:Price:InputUsdPerMillion", "0"),
            ("LabGateway:Price:OutputUsdPerMillion", "0"));
        using var zeroPriceClient = zeroPriceHost.CreateClient();
        var zeroPrice = await ShadowAsync(zeroPriceClient,
            Trace(201) with { Usage = new(1000, 200) }, budgets);
        Assert.Equal(0m, zeroPrice.Runs[0].Usage!.EstimatedCostUsd);
        Assert.Equal(["pass", "pass", "pass"],
            zeroPrice.Runs[0].Assertions.Select(a => a.Outcome));
    }

    [Theory]
    [InlineData("calls", "[]", "1..32 calls")]
    [InlineData("calls", "null", "1..32 calls")]
    [InlineData("calls", "[null]", "calls[0]: a call is required")]
    [InlineData("calls", """[{"connector":"a b","operation":"c","startedAt":"2026-12-01T09:00:00Z","durationMs":1}]""", "calls[0]: connector and operation")]
    [InlineData("calls", """[{"connector":"a","operation":"c","statusCode":42,"startedAt":"2026-12-01T09:00:00Z","durationMs":1}]""", "calls[0]: statusCode")]
    [InlineData("calls", """[{"connector":"a","operation":"c","statusCode":207,"operationSucceeded":true,"startedAt":"2026-12-01T09:00:00Z","durationMs":1}]""", "calls[0]: operationSucceeded")]
    [InlineData("calls", """[{"connector":"a","operation":"c"}]""", "calls[0]: startedAt")]
    [InlineData("calls", """[{"connector":"a","operation":"c","startedAt":"2026-12-01T09:00:00Z","durationMs":-1}]""", "calls[0]: durationMs")]
    [InlineData("calls", """[{"connector":"a","operation":"c","startedAt":"yesterday"}]""", "Invalid value at $")]
    [InlineData("calls", """[{"connector":"a","operation":"c","startedAt":"9999-12-31T23:59:59Z","durationMs":2000}]""", "calls[0]: startedAt plus durationMs")]
    [InlineData("calls", """[{"connector":"a","operation":"c","startedAt":"9999-12-31T23:59:59+14:00","durationMs":2000}]""", "calls[0]: startedAt plus durationMs")]
    [InlineData("calls", """[{"connector":"a","operation":"c","startedAt":"9999-12-31T09:59:59-14:00","durationMs":2000}]""", "calls[0]: startedAt plus durationMs")]
    [InlineData("schemaVersion", "2", "schemaVersion must be 1")]
    [InlineData("name", "\" \"", "name is required")]
    [InlineData("name", "\"trace\\tname\"", "name is required")]
    [InlineData("name", "\"trace\\u001bname\"", "name is required")]
    [InlineData("scenario", "null", "scenario is required")]
    [InlineData("scenario", "\"trace\\u007fscenario\"", "scenario is required")]
    [InlineData("agentVersion", "\"\\u0001\"", "agentVersion")]
    [InlineData("agentVersion", "\"prod\\u0085version\"", "agentVersion")]
    [InlineData("usage", """{"inputTokens":-1}""", "usage tokens")]
    public async Task Invalid_traces_are_rejected_by_both_endpoints(string field, string value, string error)
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();
        var trace = JsonSerializer.SerializeToNode(Trace(201), Json)!;
        trace[field] = JsonNode.Parse(value);

        Assert.Contains(await RejectedAsync(client, Import, trace.ToJsonString()), e => e.Contains(error));
        Assert.Contains(await RejectedAsync(client, Shadow, new JsonObject { ["trace"] = trace }.ToJsonString()), e => e.Contains(error.Replace("at $", "at $.trace")));
    }

    [Fact]
    public async Task Oversized_and_malformed_requests_are_rejected_with_the_same_error_shape()
    {
        using var host = new ApiHost();
        using var client = host.CreateClient();
        string Body(LabTrace trace, string? assertions = null) =>
            $$"""{"trace":{{JsonSerializer.Serialize(trace, Json)}},"assertions":{{assertions ?? "null"}}}""";

        Assert.Equal(["The body is not valid JSON."], await RejectedAsync(client, Import, "{"));
        Assert.Equal(["The body exceeds 256 KB."], await RejectedAsync(client, Import, new string(' ', 262145)));
        Assert.Equal(["A captured trace is required."], await RejectedAsync(client, Import, "null"));
        Assert.Equal(["A captured trace is required."], await RejectedAsync(client, Shadow, "{}"));
        Assert.Equal(["Send the body as application/json."], await RejectedAsync(client, Import, "{}", "text/plain"));
        Assert.Contains("response exceeds", (await RejectedAsync(client, Shadow, Body(Trace(201) with { Response = new('x', 64001) }))).Single());
        Assert.Contains("must not exceed 1000", (await RejectedAsync(client, Shadow, Body(With(Call(0, 201, new('x', 1001)))))).Single());
        foreach (var assertions in new[]
        {
            "[null]", """[{"id":"a","kind":"unknown"}]""", """[{"kind":"maxRetries"}]""", """[{"id":"a","kind":"maxTokens"}]""",
            """[{"id":"a","kind":"maxRetries","expected":11}]"""
        })
            Assert.Equal(["Invalid assertions."], await RejectedAsync(client, Shadow, Body(Trace(201), assertions)));
    }

    private static async Task<string[]> RejectedAsync(HttpClient client, string url, string body, string type = "application/json")
    {
        var response = await client.PostAsync(url, new StringContent(body, Encoding.UTF8, type));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("errors", Assert.Single(error.EnumerateObject()).Name);
        return error.GetProperty("errors").Deserialize<string[]>()!;
    }
}
