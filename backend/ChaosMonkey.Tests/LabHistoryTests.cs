using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Enterprise;
using ChaosMonkey.Api.Lab;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Tests;

/// <summary>
/// Shared history: every caller sees the same redacted records, the role of a key decides what it may change, and
/// reviews and baselines survive beside the outcome instead of replacing it.
/// </summary>
public sealed class LabHistoryTests : IDisposable
{
    private const string Viewer = "viewer-key-0000001", Editor = "editor-key-0000001", Admin = "operator-key-000001";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly EnterpriseCaller Ada = new("ada", EnterpriseRoles.Editor);
    private readonly string _folder = Directory.CreateTempSubdirectory("lab-history-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private sealed class ApiHost(params (string Key, string Value)[] settings) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
        }

        public HttpClient Client(string? key)
        {
            var client = CreateClient();
            if (key is not null) client.DefaultRequestHeaders.Add(EnterpriseExtensions.ApiKeyHeader, key);
            return client;
        }
    }

    private sealed class TokenFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new TokenHandler());

        private sealed class TokenHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"issued-short-token","expires_in":3600}""", Encoding.UTF8, "application/json")
                });
        }
    }

    private ApiHost Host() => new(("LabHistory:Path", _folder), ("Enterprise:ApiKey", Admin),
        ("Enterprise:Users:0:Name", "vic"), ("Enterprise:Users:0:ApiKey", Viewer),
        ("Enterprise:Users:1:Name", "ada"), ("Enterprise:Users:1:ApiKey", Editor), ("Enterprise:Users:1:Role", "editor"));

    private LabHistory Store(int maxRecords = 1000, bool excerpts = true, string? key = Admin) => new(
        Options.Create(new LabHistoryOptions { Path = _folder, MaxRecords = maxRecords, ReviewExcerpts = excerpts }),
        Options.Create(new EnterpriseOptions { ApiKey = key }), NullLogger<LabHistory>.Instance);

    private static ExperimentDefinition Healthy => new()
    {
        SchemaVersion = 1, Name = "Ticket resilience", Scenario = "Create a ticket for Ada, laptop broken, priority high",
        Connector = "ServiceNow", Operation = "CreateIncident", LatencyMs = 0, RetryDelayMs = 1
    };
    // The demo agent never makes a fifth call, so this fault is never delivered.
    private static ExperimentDefinition Undelivered => Healthy with { ExecutionMode = "sequence", Faults = [new(5, "Latency")] };

    private static LabResult Result(int minute, string outcome = "pass", ExperimentDefinition? definition = null, params string[] replies) =>
        new($"run-{minute}", new(2026, 12, 1, 12, minute, 0, TimeSpan.Zero), definition ?? Healthy, outcome,
            [.. (replies.Length == 0 ? ["Done."] : replies).Select((reply, i) => new LabRun($"{i}", $"Run {i + 1}", true, outcome, outcome == "pass" ? 100 : null, reply, 1, 0,
                [new(1, "Latency", "skipped", "Not selected: single execution applies only the first fault."), new(5, "Throttling", "skipped", "Not reached.")],
                [], [new("truth", outcome, "critical", "Wrote to ada@example.com.", []), new("retries", "pass", "critical", "Fine.", [])], [], [], [], null))]);

    private static JsonElement List(LabHistory history, int limit = 100, string? cursor = null) => JsonSerializer.SerializeToElement(history.List(Ada, limit, cursor), Json);
    private static JsonElement[] Records(JsonElement list) => [.. list.GetProperty("records").EnumerateArray()];
    private static string Key(JsonElement record) => record.GetProperty("key").GetString()!;
    private static object Export(params object?[] history) => new { schemaVersion = 1, history };
    private static JsonElement Entry(JsonElement record) => record.GetProperty("entry");
    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public void Redaction_gives_the_same_result_as_the_browser_for_the_shared_cases()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "redaction-cases.json")));
        static string[] Secrets(JsonElement c) => c.GetProperty("secrets").Deserialize<string[]>()!;
        static (string Input, string Output) Text(JsonElement c) => (c.GetProperty("input").GetString()!, c.GetProperty("output").GetString()!);

        Assert.All(file.RootElement.GetProperty("text").EnumerateArray(), c =>
            Assert.Equal(Text(c).Output, LabHistoryRedactor.Redact(Text(c).Input, Secrets(c))));
        Assert.All(file.RootElement.GetProperty("identifiers").EnumerateArray(), c =>
            Assert.Equal(Text(c).Output, LabHistoryRedactor.Identifier(Text(c).Input, Secrets(c))));
        var d = file.RootElement.GetProperty("definition");
        Assert.Equal(JsonSerializer.Serialize(d.GetProperty("output").Deserialize<ExperimentDefinition>(Json), Json),
            JsonSerializer.Serialize(LabHistoryRedactor.Definition(d.GetProperty("input").Deserialize<ExperimentDefinition>(Json)!, Secrets(d)), Json));
    }

    [Fact]
    public void Nested_percent_secret_is_redacted_from_recorded_history_and_annotations()
    {
        const string nested = "prefix-operator%252Dkey-000001-suffix";
        const string expected = "prefix-[REDACTED]-suffix";
        var history = Store();
        history.Record(Result(1, "inconclusive", Healthy with { Scenario = nested }), Ada);

        var record = history.Find(Key(Records(List(history))[0]))!;
        var annotation = history.Annotate(record, new("pass", nested), Ada)!;

        Assert.Equal(expected, annotation.Note);
        var returned = Assert.Single(Records(List(history)));
        Assert.Equal(expected, Entry(returned).GetProperty("definition").GetProperty("scenario").GetString());
        Assert.Equal(expected, returned.GetProperty("annotations")[0].GetProperty("note").GetString());
        var persisted = string.Join("", Directory.GetFiles(_folder, "*.json").Select(File.ReadAllText));
        Assert.DoesNotContain(Admin, persisted);
        Assert.DoesNotContain(nested, persisted);
    }

    [Fact]
    public void Runtime_redactor_masks_nested_unicode_escape_with_source_boundaries()
    {
        var redactor = new LabRedactor(["operator-key-000001"]);
        Assert.Equal("""😀 "[REDACTED]" 🚀""",
            redactor.Clean("""😀 "operator\\u002dkey-000001" 🚀"""));
    }

    [Fact]
    public async Task Runtime_credential_spellings_never_reach_shared_history()
    {
        const string key = "abc+def/ghi\"J";
        var forms = new[] { key, JsonSerializer.Serialize(key)[1..^1],
            JsonSerializer.Serialize(key, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })[1..^1],
            Uri.EscapeDataString(key) }.Distinct().ToArray();
        var text = string.Join(" | ", forms);
        using var host = Host();
        using var editor = host.Client(Editor);
        using var viewer = host.Client(Viewer);
        var response = await editor.PostAsJsonAsync("/api/lab/run", new LabRequest(
            Undelivered with { Name = text, Scenario = text }, key));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var result = await response.Content.ReadAsStringAsync();
        var history = await viewer.GetStringAsync("/api/lab/history");
        var stored = string.Join("", Directory.GetFiles(_folder, "r-*.json").Select(File.ReadAllText));
        Assert.NotEmpty(stored);
        Assert.All(forms, form =>
        {
            var serialized = JsonSerializer.Serialize(form, Json)[1..^1];
            Assert.DoesNotContain(serialized, result);
            Assert.DoesNotContain(serialized, history);
            Assert.DoesNotContain(serialized, stored);
        });
        Assert.Contains("[REDACTED]", result);
        Assert.Contains("[REDACTED]", stored);
    }

    [Fact]
    public async Task Every_key_sees_the_same_history_and_its_role_decides_what_it_may_change()
    {
        using var host = Host();
        using var anonymous = host.Client(null);
        using var viewer = host.Client(Viewer);
        using var editor = host.Client(Editor);
        using var admin = host.Client(Admin);

        Assert.True((await anonymous.GetFromJsonAsync<JsonElement>("/api/health/ready")).GetProperty("sharedHistory").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/lab/history")).StatusCode);
        var refused = await viewer.PostAsJsonAsync("/api/lab/run", new { definition = Healthy });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("only read", await refused.Content.ReadAsStringAsync());

        var run = await editor.PostAsJsonAsync("/api/lab/run", new { definition = Undelivered });
        Assert.Equal("inconclusive", (await Body(run)).GetProperty("outcome").GetString());
        var suite = await admin.PostAsJsonAsync("/api/lab/suite", new { tests = new[] { new { definition = Healthy } } });
        Assert.Equal(HttpStatusCode.OK, suite.StatusCode);

        var seen = await viewer.GetFromJsonAsync<JsonElement>("/api/lab/history");
        Assert.Equal("""{"name":"vic","role":"viewer"}""", seen.GetProperty("caller").GetRawText());
        Assert.Equal(2, seen.GetProperty("total").GetInt32());
        var (passed, open) = (Records(seen)[0], Records(seen)[1]);
        Assert.Equal(("shared-key", "run", "pass"), (passed.GetProperty("actor").GetString(), passed.GetProperty("source").GetString(), Entry(passed).GetProperty("outcome").GetString()));
        Assert.Equal(JsonValueKind.Null, passed.GetProperty("review").ValueKind);
        Assert.Equal("ada", open.GetProperty("actor").GetString());
        Assert.Contains("not reached", open.GetProperty("review").GetProperty("undecided").GetRawText());
        Assert.Equal(seen.GetProperty("records").GetRawText(), (await admin.GetFromJsonAsync<JsonElement>("/api/lab/history")).GetProperty("records").GetRawText());
        Assert.Single(Records(await viewer.GetFromJsonAsync<JsonElement>("/api/lab/history?limit=0")));

        var path = $"/api/lab/history/{Key(open)}";
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsync($"{path}/baseline", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await editor.PutAsync($"{path}/baseline", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PostAsJsonAsync($"{path}/annotations", new { decision = "maybe" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PostAsJsonAsync($"{path}/annotations", new { decision = "pass", note = new string('x', 2001) })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await editor.PostAsJsonAsync($"/api/lab/history/{Key(passed)}/annotations", new { decision = "pass" })).StatusCode);
        var reviewed = await editor.PostAsJsonAsync($"{path}/annotations", new { decision = "fail", note = "Asked ada@example.com, ticket 1234567890." });
        Assert.Equal(HttpStatusCode.Created, reviewed.StatusCode);
        Assert.Equal("Asked [REDACTED], ticket [REDACTED].", (await Body(reviewed)).GetProperty("note").GetString());

        open = Records(await viewer.GetFromJsonAsync<JsonElement>("/api/lab/history"))[1];
        Assert.True(open.GetProperty("baseline").GetBoolean());
        Assert.Equal("inconclusive", Entry(open).GetProperty("outcome").GetString());
        Assert.Equal(("fail", "ada"), (open.GetProperty("annotations")[0].GetProperty("decision").GetString(), open.GetProperty("annotations")[0].GetProperty("author").GetString()));
        Assert.Empty((await viewer.GetFromJsonAsync<JsonElement>("/api/lab/history/labelled-cases?limit=0&offset=1")).GetProperty("tests").EnumerateArray());
        Assert.Single((await viewer.GetFromJsonAsync<JsonElement>("/api/lab/history/labelled-cases?limit=500&offset=-1")).GetProperty("tests").EnumerateArray());
        var labelled = (await viewer.GetFromJsonAsync<JsonElement>("/api/lab/history/labelled-cases")).GetProperty("tests")[0];
        Assert.Equal(("fail", $"labelled-{open.GetProperty("experiment").GetString()}"), (labelled.GetProperty("baselineOutcome").GetString(), labelled.GetProperty("id").GetString()));

        Assert.Equal(HttpStatusCode.Forbidden, (await editor.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PutAsync($"{path}/baseline", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PostAsJsonAsync($"{path}/annotations", new { decision = "pass" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync("/api/lab/history/..%2f..%2fetc")).StatusCode);
        Assert.Single(Directory.GetFiles(_folder, "r-*.json"));
    }

    [Fact]
    public async Task Judged_production_traces_are_recorded_as_shadow_results()
    {
        using var host = Host();
        using var viewer = host.Client(Viewer);
        using var editor = host.Client(Editor);
        var body = new
        {
            trace = new
            {
                schemaVersion = 1, name = "Laptop ticket", scenario = "Create a ticket for ada@example.com", response = "Your ticket was created.",
                calls = new[] { new { connector = "ServiceNow", operation = "CreateIncident", statusCode = 503, startedAt = "2026-12-01T09:00:00Z", durationMs = 180 } }
            }
        };

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/lab/shadow", body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PostAsJsonAsync("/api/lab/shadow", new { })).StatusCode);
        Assert.Equal("fail", (await Body(await editor.PostAsJsonAsync("/api/lab/shadow", body))).GetProperty("outcome").GetString());

        var record = Assert.Single(Records(await viewer.GetFromJsonAsync<JsonElement>("/api/lab/history")));
        Assert.Equal(("shadow", "ada"), (record.GetProperty("source").GetString(), record.GetProperty("actor").GetString()));
        Assert.DoesNotContain("ada@example.com", record.GetRawText());
    }

    [Fact]
    public async Task Inconclusive_shadow_history_redacts_definition_and_response_suffix()
    {
        const string suffix = "abcdefghijklmnopqrstuvwx!tail-value";
        using var host = new ApiHost(
            ("LabHistory:Path", _folder),
            ("Enterprise:ApiKey", Admin),
            ("Enterprise:Users:0:Name", "vic"),
            ("Enterprise:Users:0:ApiKey", Viewer),
            ("Enterprise:Users:1:Name", "ada"),
            ("Enterprise:Users:1:ApiKey", Editor),
            ("Enterprise:Users:1:Role", "editor"),
            ("LabGateway:Operations:0:BearerToken", suffix));
        using var editor = host.Client(Editor);
        var body = new
        {
            trace = new
            {
                schemaVersion = 1,
                name = $"Laptop {suffix}",
                scenario = $"Create a ticket with {suffix}",
                response = $"The ticket status is unknown. suffix:{suffix}",
                calls = new[] { new { connector = "ServiceNow", operation = "CreateIncident", statusCode = 202, startedAt = "2026-12-01T09:00:00Z", durationMs = 180 } }
            }
        };

        var shadow = await Body(await editor.PostAsJsonAsync("/api/lab/shadow", body));
        Assert.Equal("inconclusive", shadow.GetProperty("outcome").GetString());
        Assert.DoesNotContain(suffix, shadow.GetProperty("runs")[0].GetProperty("agentResponse").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(suffix, shadow.GetProperty("definition").GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(suffix, shadow.GetProperty("definition").GetProperty("scenario").GetString(), StringComparison.Ordinal);

        var record = Assert.Single(Records(await editor.GetFromJsonAsync<JsonElement>("/api/lab/history")));
        Assert.DoesNotContain(suffix, record.GetRawText());
        Assert.DoesNotContain(suffix, record.GetProperty("review").GetProperty("response").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("!tail-value", record.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("!tail-value", record.GetProperty("review").GetProperty("response").GetString(), StringComparison.Ordinal);
        var entry = Entry(record);
        Assert.DoesNotContain(suffix, entry.GetProperty("definition").GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(suffix, entry.GetProperty("definition").GetProperty("scenario").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exported_history_is_validated_and_redacted_again_on_import()
    {
        using var host = Host();
        using var editor = host.Client(Editor);
        await editor.PostAsJsonAsync("/api/lab/run", new { definition = Healthy });
        var recorded = Entry(Records(await editor.GetFromJsonAsync<JsonElement>("/api/lab/history"))[0]);
        var leaky = LabHistoryRedactor.Definition(Healthy, "ServiceNow") with
        {
            Scenario = $"Use {Editor}", AgentEndpoint = "[REDACTED URL]", Faults = [new(1, "Latency", "[REDACTED]", "Create"), new(2, "Latency")]
        };
        object Record(string id, ExperimentDefinition? d = null, string outcome = "pass", double?[]? scores = null, DateTimeOffset? at = null) =>
            new { id, startedAt = at ?? DateTimeOffset.UnixEpoch, definition = d ?? Healthy, outcome, scores = scores ?? [100], simulated = true };

        var import = await editor.PostAsJsonAsync("/api/lab/history/import", Export(recorded, Record("older", leaky)));
        Assert.Equal("""{"imported":1,"skipped":1}""", await import.Content.ReadAsStringAsync());
        var older = Records(await editor.GetFromJsonAsync<JsonElement>("/api/lab/history"))[1];
        Assert.Equal("import", older.GetProperty("source").GetString());
        Assert.Equal("Use [REDACTED]", Entry(older).GetProperty("definition").GetProperty("scenario").GetString());

        using var nullBody = JsonDocument.Parse("null");
        var nullImport = await editor.PostAsJsonAsync("/api/lab/history/import", nullBody.RootElement);
        Assert.Equal(HttpStatusCode.BadRequest, nullImport.StatusCode);
        Assert.Contains("not a Laboratory history export", (await Body(nullImport)).GetProperty("errors").GetRawText());
        var nullRecords = await editor.PostAsJsonAsync("/api/lab/history/import", new { schemaVersion = 1, history = (object?)null });
        Assert.Equal(HttpStatusCode.BadRequest, nullRecords.StatusCode);

        foreach (var (body, error) in new (object, string)[]
        {
            (new { schemaVersion = 2, history = Array.Empty<object>() }, "schemaVersion 1"),
            (Export([.. Enumerable.Range(0, 101).Select(i => Record($"{i}"))]), "at most 100"),
            (new { schemaVersion = 1, history = "none" }, "not a Laboratory history export"),
            (new { schemaVersion = 1, history = Array.Empty<object>(), agentApiKey = "x" }, "not a Laboratory history export"),
            (Export([null]), "history[0]: The record is empty."),
            (Export(Record("")), "id is required"),
            (Export(Record("x", at: DateTimeOffset.UtcNow.AddDays(2))), "in the future"),
            (Export(Record("x", outcome: "great")), "Invalid outcome"),
            (Export(Record("x", scores: [101])), "Invalid scores"),
            (Export(Record("ok"), Record("x", Healthy with { Faults = [null!] })), "history[1]: Invalid faults"),
        })
        {
            var response = await editor.PostAsJsonAsync("/api/lab/history/import", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains(error, (await Body(response)).GetProperty("errors").GetRawText());
        }
        Assert.Equal(2, (await editor.GetFromJsonAsync<JsonElement>("/api/lab/history")).GetProperty("total").GetInt32());
    }

    [Fact]
    public void Reviewers_get_a_redacted_excerpt_and_what_stayed_undecided()
    {
        var history = Store();
        history.Record(Result(1, "inconclusive", null, $"Mail ada@example.com, j\u00fcrgen@b\u00fccher.example with {Admin}.", new string('x', 23) + " " + string.Concat(Enumerable.Repeat("long reply ", 300))), Ada);

        var review = Assert.Single(Records(List(history))).GetProperty("review");
        var response = review.GetProperty("response").GetString()!;
        Assert.StartsWith("Mail [REDACTED], [REDACTED] with [REDACTED].\n\nxxx", response);
        Assert.Equal(2000, response.Length);
        Assert.Equal(["truth", "Throttling", "truth", "Throttling"], review.GetProperty("undecided").EnumerateArray().Select(u => u.GetProperty("id").GetString()!));
        Assert.Equal("Run 1: Wrote to [REDACTED].", review.GetProperty("undecided")[0].GetProperty("detail").GetString());

        Store(excerpts: false).Record(Result(2, "inconclusive"), Ada, "shadow");
        var newest = Records(List(history))[0];
        Assert.Equal(("shadow", ""), (newest.GetProperty("source").GetString(), newest.GetProperty("review").GetProperty("response").GetString()));
        Assert.Equal("Wrote to [REDACTED].", newest.GetProperty("review").GetProperty("undecided")[0].GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Configured_and_later_issued_credentials_are_redacted_before_every_history_write()
    {
        const string secret = "secret/value+\"quoted\"", shortHeader = "xz+\"K";
        const string mixedSecret = "mixed/key+\"value\"";
        const string mixedJsonPercent = @"prefix-\u006dixed\/key%2B%22value%22-suffix";
        const string operatorKey = @"operator\u002dkey-000001";
        const string mixedSurrogate = "%5CuD83D%5CuDD11%2Fva%6Cue";
        var oauth = new OAuthClient { TokenUrl = "https://example.test/token", ClientId = "client", ClientSecret = secret };
        var gateway = new LabGatewayOptions
        {
            Operations = [new() { BearerToken = "tool-secret-example", OAuth = oauth }],
            DirectLine = new() { Secret = "directline-secret" },
            Agents = [new AgentProfile { ApiKey = "agent-secret", Headers = new() { ["x-custom"] = "header-secret", ["x-api-key"] = shortHeader, ["x-mixed"] = mixedSecret, ["x-surrogate"] = "🔑/value", ["x-admin"] = "operator-key-000001" } }]
        };
        var history = new LabHistory(Options.Create(new LabHistoryOptions { Path = _folder }),
            Options.Create(new EnterpriseOptions { ApiKey = Admin }), NullLogger<LabHistory>.Instance, Options.Create(gateway));

        var issue = typeof(OAuthClient).GetMethod("GetTokenAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var issued = await (Task<string>)issue.Invoke(oauth, [new TokenFactory(), CancellationToken.None])!;
        var jsonEncoded = JsonEncodedText.Encode(secret).ToString();
        var quoted = JsonEncodedText.Encode(secret, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        var urlEncoded = Uri.EscapeDataString(secret);
        var shortJson = JsonEncodedText.Encode(shortHeader).ToString();
        var shortUrl = Uri.EscapeDataString(shortHeader);
        var leak = string.Join(" ", secret, jsonEncoded, quoted, urlEncoded, issued, "tool-secret-example",
            "directline-secret", "agent-secret", "header-secret", shortHeader, shortJson, shortUrl,
            mixedJsonPercent, operatorKey, mixedSurrogate);
        var entry = new LabHistoryEntry("imported", DateTimeOffset.UnixEpoch, Healthy with { Scenario = leak }, "inconclusive", [100], true);
        var import = history.Import(JsonSerializer.SerializeToElement(new LabHistoryExport(1, [entry]), Json), Ada);
        Assert.Equal(1, import.Imported);
        var stored = history.Find(Key(Assert.Single(Records(List(history)))))!;
        history.Annotate(stored, new("pass", leak), Ada);
        history.Record(Result(1, "inconclusive", Healthy with { Scenario = leak }, leak), Ada);

        static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Object => value.EnumerateObject().SelectMany(p => Strings(p.Value)),
            JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
            _ => []
        };
        var persisted = string.Join("\n", Directory.GetFiles(_folder, "*.json").SelectMany(file =>
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            return Strings(document.RootElement).ToArray();
        }));
        foreach (var credential in new[] { secret, jsonEncoded, quoted, urlEncoded, issued, "tool-secret-example", "directline-secret", "agent-secret", "header-secret", shortHeader, shortJson, shortUrl, mixedJsonPercent, operatorKey, mixedSurrogate })
            Assert.DoesNotContain(credential, persisted);
    }

    [Fact]
    public void History_pagination_reaches_records_beyond_the_first_hundred()
    {
        var history = Store(maxRecords: 500);
        var start = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        for (var index = 1; index <= 125; index++)
            history.Record(Result(1) with { Id = $"run-{index}", StartedAt = start.AddMinutes(index) }, Ada);

        var first = List(history, 100);
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        Assert.True(history.Delete(Key(Records(first)[0])));
        Assert.True(history.Delete(Key(Records(first)[99])));
        var second = List(history, 100, cursor);
        Assert.Equal(125, first.GetProperty("total").GetInt32());
        Assert.Equal(100, Records(first).Length);
        Assert.Equal(25, Records(second).Length);
        Assert.Equal("run-125", Entry(Records(first)[0]).GetProperty("id").GetString());
        Assert.Equal("run-25", Entry(Records(second)[0]).GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public async Task Serialized_run_response_accepts_synthetic_pii_usage_and_infrastructure_fields()
    {
        using var host = Host();
        using var editor = host.Client(Editor);
        var response = await editor.PostAsJsonAsync("/api/lab/run", new { definition = Healthy });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Body(response);
        var run = body.GetProperty("runs")[0];
        Assert.True(run.TryGetProperty("infrastructureError", out var infrastructureError));
        Assert.False(infrastructureError.GetBoolean());
        Assert.Contains(run.EnumerateObject().Select(p => p.Name), name => name == "infrastructureErrorDetail");
        Assert.True(run.TryGetProperty("usage", out var usage));
        Assert.Contains(usage.EnumerateObject().Select(p => p.Name), name => name == "reportedTotalTokens");
        Assert.True(usage.TryGetProperty("usageComplete", out var usageComplete));
        Assert.True(usageComplete.GetBoolean());
        Assert.True(run.GetProperty("trace").GetArrayLength() > 0);
        var call = run.GetProperty("trace")[0];
        Assert.True(call.TryGetProperty("syntheticPiiValues", out var values));
        Assert.Equal(JsonValueKind.Array, values.ValueKind);
    }

    [Fact]
    public void Pruning_keeps_baselines_and_reviewed_records()
    {
        var history = Store(maxRecords: 3);
        string Added(LabResult result) { history.Record(result, Ada); return Key(Records(List(history))[0]); }
        var baseline = Added(Result(1));
        Assert.True(history.SetBaseline(baseline, Ada));
        var reviewed = Added(Result(2, "inconclusive"));
        history.Annotate(history.Find(reviewed)!, new("pass"), Ada);
        var dropped = Added(Result(3));
        var newest = Added(Result(4));

        Assert.Null(history.Find(dropped));
        Assert.Equal([newest, reviewed, baseline], Records(List(history)).Select(Key));
        Assert.Equal(3, List(history, 1).GetProperty("total").GetInt32());
    }

    [Fact]
    public void Pruning_reserves_a_recent_unprotected_record_when_baselines_fill_the_limit()
    {
        var history = Store(maxRecords: 1);
        history.Record(Result(1), Ada);
        var baseline = Key(Assert.Single(Records(List(history))));
        Assert.True(history.SetBaseline(baseline, Ada));
        history.Record(Result(2), Ada);
        var first = Key(Records(List(history))[0]);
        Assert.NotNull(history.Find(first));
        history.Record(Result(3), Ada);
        var records = Records(List(history));
        Assert.Equal(2, records.Length);
        Assert.Null(history.Find(first));
        Assert.Equal(baseline, Key(records[1]));
    }

    [Fact]
    public async Task Cross_replica_protection_writes_and_pruning_share_a_lock()
    {
        var writer = Store(maxRecords: 1);
        var reviewer = Store(maxRecords: 1);
        writer.Record(Result(1, "inconclusive"), Ada);
        var record = Assert.Single(Records(List(writer)));
        var key = Key(record);
        var stale = writer.Find(key)!;
        using var held = new FileStream(Path.Combine(_folder, ".history.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        using var start = new ManualResetEventSlim();

        var baseline = Task.Run(() => { start.Wait(); return reviewer.SetBaseline(key, Ada); });
        var annotation = Task.Run(() => { start.Wait(); return reviewer.Annotate(stale, new("pass"), Ada); });
        var prune = Task.Run(() => { start.Wait(); writer.Record(Result(2), Ada); });
        start.Set();
        await Task.Delay(50);
        Assert.False(baseline.IsCompleted);
        Assert.False(annotation.IsCompleted);
        Assert.False(prune.IsCompleted);

        held.Dispose();
        var (baselineWritten, annotationWritten) = (await baseline.WaitAsync(TimeSpan.FromSeconds(5)),
            await annotation.WaitAsync(TimeSpan.FromSeconds(5)));
        await prune.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(baselineWritten || annotationWritten is not null, writer.Find(key) is not null);
    }

    [Fact]
    public void A_stale_review_cannot_protect_a_pruned_record()
    {
        var history = Store(maxRecords: 1);
        history.Record(Result(1, "inconclusive"), Ada);
        var stale = history.Find(Key(Records(List(history))[0]))!;

        Assert.True(history.Delete(stale.Key));
        Assert.Null(history.Annotate(stale, new("pass"), Ada));
    }

    [Fact]
    public async Task History_api_pages_by_cursor_after_deletion_and_rejects_invalid_cursors()
    {
        using var host = Host();
        using var editor = host.Client(Editor);
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await editor.PostAsJsonAsync("/api/lab/run",
                new { definition = Healthy with { Name = $"Ticket {i}" } })).StatusCode);

        var first = await editor.GetFromJsonAsync<JsonElement>("/api/lab/history?limit=1");
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        Assert.True(Store().Delete(Key(Records(first)[0])));
        var second = await editor.GetFromJsonAsync<JsonElement>($"/api/lab/history?limit=1&cursor={Uri.EscapeDataString(cursor)}");
        var invalid = await editor.GetAsync("/api/lab/history?cursor=..%2Fsecret");

        Assert.Equal((3, 2), (first.GetProperty("total").GetInt32(), second.GetProperty("total").GetInt32()));
        Assert.Single(first.GetProperty("records").EnumerateArray());
        Assert.Single(second.GetProperty("records").EnumerateArray());
        Assert.NotEqual(Key(Records(first)[0]), Key(Records(second)[0]));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public void The_latest_decision_per_experiment_becomes_a_labelled_case()
    {
        var history = Store();
        LabHistoryRecord Open(int minute, ExperimentDefinition definition)
        {
            history.Record(Result(minute, "inconclusive", definition), Ada);
            return history.Find(Key(Records(List(history))[0]))!;
        }
        var first = Open(1, Healthy with { AgentVersion = "v1", Name = new string('n', 20) + " " + new string('m', 20) + string.Concat(Enumerable.Repeat(" name", 30)) });
        var second = Open(2, first.Entry.Definition with { AgentVersion = "v2" });
        var unclear = Open(3, Healthy with { Name = "Unclear" });
        history.Annotate(first, new("pass"), Ada);
        var originalId = JsonSerializer.SerializeToElement(history.LabelledCases(), Json).GetProperty("tests")[0].GetProperty("id").GetString();
        history.Annotate(second, new("pass"), Ada);
        history.Annotate(second, new("fail", "Looked again."), Ada);
        history.Annotate(unclear, new("pass"), Ada);
        history.Annotate(unclear, new("unclear"), Ada);

        Assert.Equal(first.Experiment, second.Experiment);
        var labelled = Assert.Single(JsonSerializer.SerializeToElement(history.LabelledCases(), Json).GetProperty("tests").EnumerateArray());
        Assert.Equal($"labelled-{first.Experiment}", originalId);
        Assert.Equal(originalId, labelled.GetProperty("id").GetString());
        Assert.Equal(("fail", 120), (labelled.GetProperty("baselineOutcome").GetString(), labelled.GetProperty("name").GetString()!.Length));
        Assert.Equal("backend-simulation", labelled.GetProperty("baselineExecutionSource").GetString());
    }

    [Fact]
    public void Labelled_cases_keep_execution_source_only_for_server_runs()
    {
        var history = Store();
        var cases = new[]
        {
            (Name: "Server simulation", Origin: "run", Transport: "simulation", Expected: "backend-simulation"),
            (Name: "Gateway run", Origin: "run", Transport: "gateway", Expected: "gateway"),
            (Name: "Direct Line run", Origin: "run", Transport: "directline", Expected: "directline"),
            (Name: "Unknown transport", Origin: "run", Transport: "unrecognized", Expected: (string?)null),
            (Name: "Imported record", Origin: "import", Transport: "gateway", Expected: (string?)null),
            (Name: "Shadow record", Origin: "shadow", Transport: "gateway", Expected: (string?)null),
        };
        foreach (var (testCase, index) in cases.Select((testCase, index) => (testCase, index)))
        {
            history.Record(Result(index + 1, "inconclusive",
                Healthy with { Name = testCase.Name, Transport = testCase.Transport }), Ada, testCase.Origin);
            var stored = history.Find(Key(Records(List(history))[0]))!;
            Assert.Equal(testCase.Origin, stored.Source);
            history.Annotate(stored, new("fail"), Ada);
        }

        var labelled = JsonSerializer.SerializeToElement(history.LabelledCases(), Json).GetProperty("tests")
            .EnumerateArray().ToArray();
        var parts = new[] { 0, 4 }.SelectMany(offset => JsonSerializer.SerializeToElement(history.LabelledCases(4, offset), Json)
            .GetProperty("tests").EnumerateArray()).Select(item => item.GetRawText());
        Assert.Equal(labelled.Select(item => item.GetRawText()), parts);
        foreach (var testCase in cases)
        {
            var entry = Assert.Single(labelled, item => item.GetProperty("name").GetString() == testCase.Name);
            if (testCase.Expected is null)
                Assert.True(!entry.TryGetProperty("baselineExecutionSource", out var source) || source.ValueKind == JsonValueKind.Null);
            else
                Assert.Equal(testCase.Expected, entry.TryGetProperty("baselineExecutionSource", out var source) ? source.GetString() : null);
        }
    }

    [Fact]
    public void Damaged_files_and_a_failing_disk_do_not_cost_results()
    {
        var history = Store();
        var saved = Result(1);
        Assert.Same(saved, history.Record(saved, Ada));
        Assert.DoesNotContain("sharedHistoryRecorded", JsonSerializer.Serialize(saved, Json));
        File.WriteAllText(Path.Combine(_folder, $"r-{0:x16}-{new string('0', 32)}.json"), "{");
        Assert.Single(Records(List(history)));

        Directory.Delete(_folder, recursive: true);
        var result = Result(2);
        var unrecorded = history.Record(result, Ada);
        Assert.Equal(result with { SharedHistoryRecorded = false }, unrecorded);
        Assert.Contains("\"sharedHistoryRecorded\":false", JsonSerializer.Serialize(unrecorded, Json));
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public async Task Without_a_folder_nothing_is_stored_and_there_are_no_history_endpoints()
    {
        using var host = new ApiHost();
        using var client = host.Client(null);
        Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/health/ready")).GetProperty("sharedHistory").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/lab/run", new { definition = Healthy })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/lab/history")).StatusCode);
    }

    [Fact]
    public void Disabled_history_rejects_mutations_without_acquiring_the_history_lock()
    {
        var history = new LabHistory(Options.Create(new LabHistoryOptions()),
            Options.Create(new EnterpriseOptions { ApiKey = Admin }), NullLogger<LabHistory>.Instance);
        var entry = new LabHistoryEntry("run", DateTimeOffset.UtcNow, Healthy, "inconclusive", [100], true);
        var record = new LabHistoryRecord("key", "experiment", entry, "ada", DateTimeOffset.UtcNow, "run", null);
        var import = JsonSerializer.SerializeToElement(Export(new
        {
            id = "imported", startedAt = DateTimeOffset.UnixEpoch, definition = Healthy, outcome = "pass", scores = new[] { 100 }, simulated = true
        }), Json);

        Assert.False(history.Enabled);
        Assert.False(history.SetBaseline("key", Ada));
        Assert.Null(history.Annotate(record, new("pass"), Ada));
        Assert.False(history.Delete("key"));
        var result = history.Import(import, Ada);
        Assert.Equal((0, 1, 0), (result.Imported, result.Skipped, result.Errors.Length));
    }

    [Fact]
    public void History_does_not_start_without_a_key_or_with_a_senseless_limit()
    {
        Assert.Contains("Enterprise:ApiKey", Assert.Throws<InvalidOperationException>(() => Store(key: null)).Message);
        Assert.Throws<InvalidOperationException>(() => Store(maxRecords: 0));
        using var host = new ApiHost(("LabHistory:Path", _folder));
        Assert.Throws<InvalidOperationException>(() => host.CreateClient());
    }

    [Theory]
    [InlineData("ada", "short", "editor")]
    [InlineData("ada", "key with spaces 01", "editor")]
    [InlineData("ada", Admin, "editor")]
    [InlineData("ada", Editor, "owner")]
    [InlineData("Shared-Key", Editor, "editor")]
    [InlineData("ada lovelace", Editor, "editor")]
    [InlineData("", Editor, "editor")]
    public void Ambiguous_or_weak_users_stop_the_start(string name, string key, string role)
    {
        var services = new ServiceCollection();
        services.AddEnterprise(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Enterprise:ApiKey"] = Admin, ["Enterprise:Users:0:Name"] = name, ["Enterprise:Users:0:ApiKey"] = key, ["Enterprise:Users:0:Role"] = role
        }).Build());
        using var provider = services.BuildServiceProvider();
        Assert.Contains("Enterprise:Users", Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<EnterpriseOptions>>().Value).Message);
    }
}
