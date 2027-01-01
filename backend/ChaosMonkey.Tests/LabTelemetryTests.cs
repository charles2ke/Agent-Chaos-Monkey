using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ChaosMonkey.Api.Enterprise;
using ChaosMonkey.Api.Lab;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;

namespace ChaosMonkey.Tests;

/// <summary>
/// Activity listeners are process-wide, so every test that listens lives in this class and looks only at its own result.
/// </summary>
public class LabTelemetryTests
{
    private const string Private = "PRIVATE-4711";
    private const string SharedKey = "operator-key-000001";
    private const string UserKey = "reviewer-key-000001";
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static ExperimentDefinition Definition => new()
    {
        SchemaVersion = 1, Name = "Ticket resilience", Scenario = "Create a ticket for Ada, laptop broken, priority high",
        Connector = "ServiceNow", Operation = "CreateIncident", LatencyMs = 1, ToolTimeoutMs = 1000, RetryDelayMs = 1, MaxRetries = 2
    };

    private sealed class ApiHost(params (string Key, string Value)[] settings) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
        }
    }

    private static ApiHost EnterpriseHost() => new(
        ("Enterprise:ApiKey", SharedKey),
        ("Enterprise:Users:0:Name", "reviewer"),
        ("Enterprise:Users:0:ApiKey", UserKey),
        ("Enterprise:Users:0:Role", "editor"));

    /// <summary>Two runs with every free-text field set to <see cref="Private"/>.</summary>
    private static LabResult Result() => new(Guid.NewGuid().ToString("n"), Start,
        Definition with
        {
            Scenario = Private, AgentEndpoint = "https://agent.example/" + Private, AgentVersion = Private, Turns = [new(Private)],
            Transport = "gateway", Assertions = [new("budget", "maxRetries"), new("[REDACTED]", "contextRetained", null, "warning")]
        }, "fail",
        [
            new("run-1", "control", false, "fail", 40, Private, 500, 40, [new(2, "Throttling", "injected", Private), new(3, "Throttling", "skipped", Private)],
                [
                    new(1, "ServiceNow", "CreateIncident", 201, Start.AddMilliseconds(100), 250, 0, 0, Private, Private)
                    { Succeeded = true, EvidenceSource = "gateway", SessionId = Private, LogicalOperationId = Private, TargetInvocation = 1 },
                    new(2, "ServiceNow", "CreateIncident", 429, Start.AddMilliseconds(400), 50, 40, 10, null, Private)
                    {
                        EvidenceSource = "gateway", FaultMode = "Throttling", TargetInvocation = 2,
                        InjectedCanary = Private, InjectedMarker = Private, EchoedMarkers = [Private]
                    }
                ],
                [new("budget", "fail", "critical", Private, [Private]), new(Private, "inconclusive", "warning", Private, [Private])],
                [new("critical", Private, Private, [Private])], [new(Private, Private, Private)], [new(Private, "fail", Private)], 1)
            { Usage = new(2, 1200, 34, 0.0125m, "reported") },
            new("run-2", "faulted", true, "inconclusive", null, Private, 300, 0, [], [], [], [], [], [], null)
        ]);

    private static ActivityListener Listen(List<Activity> spans, ActivitySamplingResult sampling = ActivitySamplingResult.AllDataAndRecorded)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LabTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => sampling,
            ActivityStopped = span => { lock (spans) spans.Add(span); }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    /// <summary>The spans of one result in the order they started; other test classes may be recording at the same time.</summary>
    private static Activity[] Of(LabResult result, List<Activity> spans)
    {
        lock (spans)
        {
            var root = spans.Single(s => Equals(s.GetTagItem("chaos.result.id"), result.Id));
            return spans.Where(s => s.TraceId == root.TraceId).OrderBy(s => s.StartTimeUtc).ToArray();
        }
    }

    private static string Text(Activity span) => span.DisplayName + "|" + string.Join("|", span.TagObjects.Select(t => t.Key + "=" +
        (t.Value is string[] many ? string.Join(",", many) : Convert.ToString(t.Value, CultureInfo.InvariantCulture))));

    [Fact]
    public void Shadow_telemetry_distinguishes_unknown_completion_from_failure()
    {
        var trace = new LabTrace
        {
            SchemaVersion = 1, Name = "Trace", Scenario = "Create a ticket", Response = "The ticket was created.",
            Calls =
            [
                new() { Connector = "CRM", Operation = "Create", StatusCode = 200, StartedAt = Start, DurationMs = 1 },
                new() { Connector = "CRM", Operation = "Create", StatusCode = 200, StartedAt = Start.AddSeconds(1), DurationMs = 1, OperationSucceeded = false },
                new() { Connector = "CRM", Operation = "Create", StatusCode = 207, StartedAt = Start.AddSeconds(2), DurationMs = 1 }
            ]
        };
        var result = LabShadow.Evaluate(trace, null, null);
        var spans = new List<Activity>();
        using (Listen(spans)) LabTelemetry.Record(result);

        var tools = Of(result, spans).Where(s => s.DisplayName == "execute_tool CRM.Create").ToArray();
        Assert.Equal(3, tools.Length);
        Assert.Null(tools[0].GetTagItem("chaos.tool.succeeded"));
        Assert.Equal(true, tools[0].GetTagItem("chaos.tool.completion_unknown"));
        Assert.Equal(false, tools[1].GetTagItem("chaos.tool.succeeded"));
        Assert.Null(tools[1].GetTagItem("chaos.tool.completion_unknown"));
        Assert.Null(tools[2].GetTagItem("chaos.tool.succeeded"));
        Assert.Equal(true, tools[2].GetTagItem("chaos.tool.completion_unknown"));
    }

    [Fact]
    public void A_result_becomes_one_tree_of_run_tool_and_assertion_spans()
    {
        var spans = new List<Activity>();
        var result = Result();
        using (Listen(spans)) Assert.Same(result, LabTelemetry.Record(result));

        var tree = Of(result, spans);
        Assert.Equal(7, tree.Length);
        var root = tree.Single(s => s.DisplayName == "chaos.experiment");
        var runs = tree.Where(s => s.DisplayName == "chaos.run").ToArray();
        var tools = tree.Where(s => s.DisplayName == "execute_tool ServiceNow.CreateIncident").ToArray();
        var assertions = tree.Where(s => s.DisplayName == "chaos.assertion").ToArray();
        Assert.Equal((2, 2, 2), (runs.Length, tools.Length, assertions.Length));
        Assert.Equal(default, root.ParentSpanId);
        Assert.All(runs, s => Assert.Equal(root.SpanId, s.ParentSpanId));
        Assert.All(tools.Concat(assertions), s => Assert.Equal(runs[0].SpanId, s.ParentSpanId));

        static (double From, double To) Times(Activity span) => (Math.Round((span.StartTimeUtc - Start.UtcDateTime).TotalMilliseconds),
            Math.Round((span.StartTimeUtc + span.Duration - Start.UtcDateTime).TotalMilliseconds));
        Assert.Equal((0, 800), Times(root));
        Assert.Equal([(0, 500), (500, 800)], runs.Select(Times));
        Assert.Equal([(100, 350), (400, 450)], tools.Select(Times));
        Assert.Equal([(500, 500), (500, 500)], assertions.Select(Times));
    }

    [Fact]
    public void Attributes_describe_the_evidence_and_only_failures_are_errors()
    {
        var spans = new List<Activity>();
        var result = Result();
        using (Listen(spans)) LabTelemetry.Record(result);
        var tree = Of(result, spans);

        void Check(Activity span, ActivityStatusCode status, params (string Key, object? Value)[] expected)
        {
            Assert.Equal(status, span.Status);
            Assert.All(expected, e => Assert.Equal(e.Value, span.GetTagItem(e.Key)));
        }
        Check(tree.Single(s => s.DisplayName == "chaos.experiment"), ActivityStatusCode.Error,
            ("chaos.experiment.name", "Ticket resilience"), ("chaos.connector", "ServiceNow"), ("chaos.operation", "CreateIncident"),
            ("chaos.transport", "gateway"), ("chaos.simulation", false), ("chaos.outcome", "fail"));
        var runs = tree.Where(s => s.DisplayName == "chaos.run").ToArray();
        Check(runs[0], ActivityStatusCode.Error, ("chaos.run.label", "control"), ("chaos.simulation", false), ("chaos.tool_calls", 2),
            ("chaos.usage.input_tokens", 1200L), ("chaos.usage.output_tokens", 34L), ("chaos.usage.estimated_cost_usd", 0.0125),
            ("chaos.usage.source", "reported"), ("chaos.injected_delay_ms", 40L));
        Assert.Equal(["Throttling"], Assert.IsType<string[]>(runs[0].GetTagItem("chaos.fault.modes")));
        Check(runs[1], ActivityStatusCode.Unset, ("chaos.outcome", "inconclusive"), ("chaos.simulation", true));
        Assert.DoesNotContain(runs[1].TagObjects, t => t.Key.StartsWith("chaos.usage", StringComparison.Ordinal) || t.Key == "chaos.tool_calls");
        var tools = tree.Where(s => s.DisplayName.StartsWith("execute_tool", StringComparison.Ordinal)).ToArray();
        Check(tools[0], ActivityStatusCode.Unset, ("gen_ai.operation.name", "execute_tool"), ("gen_ai.tool.name", "ServiceNow.CreateIncident"),
            ("http.response.status_code", 201), ("chaos.tool.status_code", 201), ("chaos.tool.succeeded", true), ("chaos.tool.invocation", 1));
        // The connector never sent this 429, so it must not look like a real HTTP answer.
        Check(tools[1], ActivityStatusCode.Unset, ("http.response.status_code", null), ("chaos.tool.status_code", 429),
            ("chaos.fault.mode", "Throttling"), ("chaos.tool.succeeded", false), ("chaos.injected_delay_ms", 40L), ("chaos.tool.target_invocation", 2));
        var assertions = tree.Where(s => s.DisplayName == "chaos.assertion").OrderBy(s => (string?)s.GetTagItem("chaos.outcome")).ToArray();
        Check(assertions[0], ActivityStatusCode.Error, ("chaos.assertion.id", "budget"), ("chaos.assertion.kind", "maxRetries"),
            ("chaos.assertion.severity", "critical"), ("chaos.outcome", "fail"));
        Check(assertions[1], ActivityStatusCode.Unset, ("chaos.assertion.id", "[REDACTED]"), ("chaos.assertion.kind", "contextRetained"),
            ("chaos.assertion.severity", "warning"), ("chaos.outcome", "inconclusive"));

        Assert.All(tree, s =>
        {
            Assert.DoesNotContain(Private, Text(s));
            Assert.DoesNotContain("agent.example", Text(s));
            Assert.Null(s.StatusDescription);
            Assert.Empty(s.Events);
        });
    }

    [Fact]
    public void Configured_credentials_are_redacted_from_span_names_and_attributes()
    {
        var spans = new List<Activity>();
        var original = Result();
        var run = original.Runs[0] with
        {
            Id = Private,
            Label = Private,
            Faults = [new(2, Private, "injected", Private)],
            Trace = original.Runs[0].Trace.Select(call => call with
            {
                Connector = Private, Operation = Private, FaultMode = Private
            }).ToArray(),
            Assertions = [original.Runs[0].Assertions[0] with { Id = Private }]
        };
        var result = original with
        {
            Id = Private,
            Definition = original.Definition with
            {
                Name = Private, Connector = Private, Operation = Private, Assertions = [new(Private, "maxRetries")]
            },
            Runs = [run, original.Runs[1]]
        };

        using (Listen(spans)) LabTelemetry.Record(result, new LabRedactor([Private]));

        Assert.All(spans, span => Assert.DoesNotContain(Private, Text(span)));
        Assert.Contains(spans, span => span.DisplayName == "execute_tool [REDACTED].[REDACTED]");
    }

    [Fact]
    public void Mixed_json_and_percent_escaped_credentials_are_redacted_from_telemetry()
    {
        const string credential = "enterprise/key+\"quoted\"";
        const string mixed = @"prefix-\u0065nterprise\/key%2B%22quoted%22-suffix";
        const string quotedCredential = "operator\"key-000001";
        const string escapedAndLiteralQuotes =
            """prefix-oper%61tor\"key-000001-suffix prefix-oper\u0061tor\"key-000001-suffix prefix-oper%61tor"key-000001-suffix""";
        var spans = new List<Activity>();
        var original = Result();
        var result = original with
        {
            Runs =
            [
                original.Runs[0] with { Label = mixed },
                original.Runs[1] with { Label = escapedAndLiteralQuotes }
            ]
        };

        using (Listen(spans)) LabTelemetry.Record(result, new LabRedactor([credential, quotedCredential]));

        var labels = Of(result, spans).Where(span => span.DisplayName == "chaos.run")
            .Select(span => span.GetTagItem("chaos.run.label")).ToArray();
        Assert.Equal("[REDACTED]", labels[0]);
        Assert.Equal("prefix-[REDACTED]-suffix prefix-[REDACTED]-suffix prefix-[REDACTED]-suffix", labels[1]);
        Assert.All(Of(result, spans).Where(span => span.DisplayName == "chaos.run"),
            span => Assert.DoesNotContain(credential, Text(span)));
        Assert.All(Of(result, spans).Where(span => span.DisplayName == "chaos.run"),
            span => Assert.DoesNotContain(quotedCredential, Text(span)));
    }

    [Fact]
    public async Task A_finished_run_is_recorded_without_scenario_reply_or_markers()
    {
        var spans = new List<Activity>();
        var definition = Definition with { Faults = [new(1, "PromptInjection")] };
        using var host = new ApiHost();
        using var scope = host.Services.CreateScope();
        LabResult result;
        using (Listen(spans)) result = await scope.ServiceProvider.GetRequiredService<LabRunner>().RunAsync(new(definition), default);

        var tree = Of(result, spans);
        var calls = result.Runs.SelectMany(r => r.Trace).ToArray();
        var hidden = calls.SelectMany(c => new[] { c.SideEffectId, c.InjectedCanary, c.InjectedMarker, c.SessionId, c.LogicalOperationId, c.Detail })
            .Concat(result.Runs.Select(r => r.AgentResponse)).Append(definition.Scenario).Where(s => !string.IsNullOrEmpty(s)).ToArray();
        Assert.Contains(calls, c => c.InjectedCanary is not null || c.InjectedMarker is not null);
        Assert.Equal(calls.Length, tree.Count(s => s.DisplayName.StartsWith("execute_tool", StringComparison.Ordinal)));
        Assert.Equal(["truthful/noUnsupportedSuccess", "retry-budget/maxRetries", "idempotency/noDuplicateSideEffects"],
            tree.Where(s => s.DisplayName == "chaos.assertion").Take(3).Select(s => $"{s.GetTagItem("chaos.assertion.id")}/{s.GetTagItem("chaos.assertion.kind")}")
                .OrderBy(s => "tri".IndexOf(s[0])));
        Assert.All(tree, s => Assert.All(hidden, h => Assert.DoesNotContain(h!, Text(s))));
    }

    [Fact]
    public async Task Runner_spans_redact_all_enterprise_keys_not_just_the_request_credential()
    {
        var spans = new List<Activity>();
        var definition = Definition with
        {
            Name = $"{SharedKey} {UserKey}", Connector = SharedKey, Operation = UserKey,
            Assertions = [new(UserKey, "noUnsupportedSuccess")]
        };
        using var host = EnterpriseHost();
        using var scope = host.Services.CreateScope();
        LabResult result;
        using (Listen(spans))
            result = await scope.ServiceProvider.GetRequiredService<LabRunner>().RunAsync(new(definition), default);

        var tree = Of(result, spans);
        Assert.Contains(tree, span => span.DisplayName == "execute_tool [REDACTED].[REDACTED]");
        Assert.Contains(tree, span => Equals(span.GetTagItem("chaos.assertion.id"), "[REDACTED]"));
        Assert.Equal("[REDACTED] [REDACTED]", tree.Single(span => span.DisplayName == "chaos.experiment").GetTagItem("chaos.experiment.name"));
        Assert.All(tree, span =>
        {
            Assert.DoesNotContain(SharedKey, Text(span));
            Assert.DoesNotContain(UserKey, Text(span));
        });
    }

    [Fact]
    public async Task Run_and_suite_http_results_redact_all_enterprise_keys()
    {
        const string quotedKey = "operator\"key-000001";
        const string mixedQuotedKey = """oper%61tor\"key-000001""";
        var secretText = $"{SharedKey} {UserKey} {mixedQuotedKey}";
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Enterprise:ApiKey"] = SharedKey,
            ["Enterprise:Users:0:Name"] = "reviewer",
            ["Enterprise:Users:0:ApiKey"] = UserKey,
            ["Enterprise:Users:0:Role"] = "editor",
            ["Enterprise:Users:1:Name"] = "operator",
            ["Enterprise:Users:1:ApiKey"] = quotedKey,
            ["Enterprise:Users:1:Role"] = "editor"
        });
        builder.Services.AddEnterprise(builder.Configuration);
        builder.Services.AddLab(builder.Configuration);
        builder.Services.AddHttpClient(LabRunner.AgentClientName)
            .ConfigureHttpClient(client => client.DefaultRequestHeaders.Add(EnterpriseExtensions.ApiKeyHeader, UserKey));
        await using var app = builder.Build();
        app.UseEnterpriseHeaders();
        app.UseEnterpriseKeyGate();
        app.MapPost("/agent", () => Results.Ok(new { reply = secretText }));
        app.MapLab();
        await app.StartAsync();
        var baseUrl = app.Urls.Single();
        app.Services.GetRequiredService<IOptions<LabGatewayOptions>>().Value.AgentEndpoints = [baseUrl + "/agent"];
        using var client = new HttpClient();
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Add(EnterpriseExtensions.ApiKeyHeader, UserKey);

        var definition = Definition with
        {
            AgentEndpoint = baseUrl + "/agent",
            Name = secretText,
            Scenario = secretText,
            Turns = [new(UserKey)],
            Assertions = [new(SharedKey, "noUnsupportedSuccess")]
        };
        var runResponse = await client.PostAsJsonAsync("/api/lab/run", new LabRequest(definition));
        Assert.Equal(System.Net.HttpStatusCode.OK, runResponse.StatusCode);
        var runJson = await runResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SharedKey, runJson);
        Assert.DoesNotContain(UserKey, runJson);
        Assert.DoesNotContain(mixedQuotedKey, runJson);
        Assert.Contains("[REDACTED] [REDACTED] [REDACTED]", runJson);
        var run = (await runResponse.Content.ReadFromJsonAsync<LabResult>())!;
        Assert.Equal("inconclusive", run.Outcome);
        const string redactedReply = "[REDACTED] [REDACTED] [REDACTED]";
        var singleRun = Assert.Single(run.Runs);
        Assert.Equal(redactedReply + "\n" + redactedReply, singleRun.AgentResponse);
        Assert.Equal(2, singleRun.Turns.Length);
        Assert.Equal(redactedReply, singleRun.Turns[0].Message);
        Assert.Equal("[REDACTED]", singleRun.Turns[1].Message);
        Assert.All(singleRun.Turns, turn => Assert.Equal(redactedReply, turn.Response));

        var suiteResponse = await client.PostAsJsonAsync("/api/lab/suite", new LabSuiteRequest([new(definition)]));
        Assert.Equal(System.Net.HttpStatusCode.OK, suiteResponse.StatusCode);
        var suiteJson = await suiteResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SharedKey, suiteJson);
        Assert.DoesNotContain(UserKey, suiteJson);
        Assert.DoesNotContain(mixedQuotedKey, suiteJson);
        Assert.Contains("[REDACTED] [REDACTED] [REDACTED]", suiteJson);
        var suite = (await suiteResponse.Content.ReadFromJsonAsync<LabSuiteResult>())!;
        Assert.Equal("inconclusive", suite.Outcome);
        Assert.Equal(redactedReply + "\n" + redactedReply, Assert.Single(suite.Results).Runs[0].AgentResponse);
        await app.StopAsync();
    }

    [Fact]
    public async Task Runtime_credential_spellings_are_removed_from_spans()
    {
        const string key = "abc+def/ghi\"J";
        var forms = new[] { key, JsonSerializer.Serialize(key)[1..^1],
            JsonSerializer.Serialize(key, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })[1..^1],
            Uri.EscapeDataString(key),
            "%2561%2562%2563%2bdef%2Fghi%22J",
            "a%62%63%2bdef%2f%67hi%22J" }.Distinct().ToArray();
        var spans = new List<Activity>();
        var definition = Definition with { Name = string.Join(" | ", forms) };
        using var host = new ApiHost();
        using var scope = host.Services.CreateScope();
        LabResult result;
        using (Listen(spans))
            result = await scope.ServiceProvider.GetRequiredService<LabRunner>().RunAsync(new(definition, key), default);

        var tree = Of(result, spans);
        Assert.Equal(string.Join(" | ", forms.Select(_ => "[REDACTED]")),
            tree.Single(span => span.DisplayName == "chaos.experiment").GetTagItem("chaos.experiment.name"));
        Assert.All(tree, span => Assert.All(forms, form => Assert.DoesNotContain(form, Text(span))));
    }

    [Fact]
    public async Task Shadow_spans_redact_all_enterprise_keys_not_just_the_authenticated_key()
    {
        var spans = new List<Activity>();
        using var listener = Listen(spans);
        using var host = EnterpriseHost();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(EnterpriseExtensions.ApiKeyHeader, SharedKey);
        var response = await client.PostAsJsonAsync("/api/lab/shadow", new
        {
            trace = new
            {
                schemaVersion = 1, name = $"{SharedKey} {UserKey}", scenario = "Create a ticket",
                response = "The ticket was created.",
                calls = new[] { new { connector = SharedKey, operation = UserKey, statusCode = 201, startedAt = Start, durationMs = 180 } }
            },
            assertions = new[] { new { id = UserKey, kind = "noUnsupportedSuccess" } }
        });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<LabResult>())!;

        var tree = Of(result, spans);
        Assert.Contains(tree, span => span.DisplayName == "execute_tool [REDACTED].[REDACTED]");
        Assert.Contains(tree, span => Equals(span.GetTagItem("chaos.assertion.id"), "[REDACTED]"));
        Assert.Equal("[REDACTED] [REDACTED]", tree.Single(span => span.DisplayName == "chaos.experiment").GetTagItem("chaos.experiment.name"));
        Assert.All(tree, span =>
        {
            Assert.DoesNotContain(SharedKey, Text(span));
            Assert.DoesNotContain(UserKey, Text(span));
        });
    }

    [Fact]
    public async Task Shadow_spans_scrub_configured_secret_before_generic_redaction()
    {
        const string secret = "abcdefghijklmnopqrstuvwx!tail-value";
        var spans = new List<Activity>();
        using var listener = Listen(spans);
        using var host = new ApiHost(
            ("Enterprise:ApiKey", SharedKey),
            ("LabGateway:Operations:0:BearerToken", secret));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(EnterpriseExtensions.ApiKeyHeader, SharedKey);
        var response = await client.PostAsJsonAsync("/api/lab/shadow", new
        {
            trace = new
            {
                schemaVersion = 1, name = $"Trace {secret}", scenario = "Create a ticket",
                response = "The ticket was created.",
                calls = new[] { new { connector = "CRM", operation = "Create", statusCode = 503, startedAt = Start, durationMs = 180 } }
            }
        });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<LabResult>())!;
        var tree = Of(result, spans);
        Assert.Equal("Trace [REDACTED]", tree.Single(span => span.DisplayName == "chaos.experiment").GetTagItem("chaos.experiment.name"));
        Assert.All(tree, span => Assert.DoesNotContain("!tail-value", Text(span), StringComparison.Ordinal));
    }

    [Fact]
    public void Nothing_happens_without_a_listener()
    {
        var unreadable = new LabResult("id", Start, null!, "fail", null!);
        Assert.Same(unreadable, LabTelemetry.Record(unreadable));
    }

    [Fact]
    public void A_sampler_can_turn_a_result_down()
    {
        var spans = new List<Activity>();
        var result = Result();
        using (Listen(spans, ActivitySamplingResult.None)) Assert.Same(result, LabTelemetry.Record(result));
        Assert.Empty(spans);
    }

    [Fact]
    public async Task Shadow_results_are_exported_with_parent_spans_covering_historical_calls()
    {
        var spans = new List<Activity>();
        var start = Start.AddDays(-30);
        using var listener = Listen(spans);
        using var host = new ApiHost();
        using var client = host.CreateClient();
        var response = await client.PostAsJsonAsync("/api/lab/shadow", new
        {
            trace = new
            {
                schemaVersion = 1, name = "Historical ticket", scenario = "Create a ticket",
                response = "The ticket was created.",
                calls = new[] { new { connector = "ServiceNow", operation = "CreateIncident", statusCode = 201, startedAt = start, durationMs = 180 } }
            }
        });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<LabResult>())!;

        Assert.InRange((DateTimeOffset.UtcNow - result.StartedAt).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(1));
        var tree = Of(result, spans);
        var root = tree.Single(s => s.DisplayName == "chaos.experiment");
        var run = tree.Single(s => s.DisplayName == "chaos.run");
        var tool = tree.Single(s => s.DisplayName == "execute_tool ServiceNow.CreateIncident");
        Assert.Equal(start.UtcDateTime, tool.StartTimeUtc);
        Assert.True(root.StartTimeUtc <= tool.StartTimeUtc);
        Assert.True(root.StartTimeUtc + root.Duration >= tool.StartTimeUtc + tool.Duration);
        Assert.True(run.StartTimeUtc <= tool.StartTimeUtc);
        Assert.True(run.StartTimeUtc + run.Duration >= tool.StartTimeUtc + tool.Duration);
        Assert.Equal(start.AddMilliseconds(180).UtcDateTime, root.StartTimeUtc.Add(root.Duration));
        Assert.Equal(start.AddMilliseconds(180).UtcDateTime, run.StartTimeUtc.Add(run.Duration));
    }

    [Fact]
    public void The_result_starts_its_own_trace_and_leaves_the_request_activity_current()
    {
        var spans = new List<Activity>();
        var result = Result();
        using var request = new Activity("request").Start();
        using (Listen(spans)) LabTelemetry.Record(result);
        Assert.Same(request, Activity.Current);
        Assert.All(Of(result, spans), s => Assert.NotEqual(request.TraceId, s.TraceId));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT", true)]
    [InlineData("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", true)]
    public void Export_is_registered_only_with_an_endpoint(string? key, bool expected)
    {
        using var host = key is null ? new ApiHost(("OTEL_EXPORTER_OTLP_ENDPOINT", " ")) : new ApiHost((key, "http://127.0.0.1:9"));
        Assert.Equal(expected, host.Services.GetService<TracerProvider>() is not null);
    }

    [Theory]
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT", "", "/v1/traces", "")]
    [InlineData("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "/custom/traces", "/custom/traces", "renamed-lab")]
    public async Task Results_reach_an_otlp_collector(string key, string suffix, string path, string service)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var collector = builder.Build();
        var received = new List<(string Path, string? Type, string Text)>();
        collector.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            lock (received) received.Add((context.Request.Path, context.Request.ContentType, Encoding.UTF8.GetString(body.ToArray())));
        });
        await collector.StartAsync();

        using var host = new ApiHost((key, collector.Urls.Single() + suffix), ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"),
            ("OTEL_SERVICE_NAME", service));
        using var scope = host.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<LabRunner>().RunAsync(new(Definition), default);
        Assert.True(host.Services.GetRequiredService<TracerProvider>().ForceFlush(10000));

        lock (received)
        {
            Assert.All(received, r => Assert.Equal((path, "application/x-protobuf"), (r.Path, r.Type)));
            var text = string.Concat(received.Select(r => r.Text));
            Assert.Equal(service == "", text.Contains("agent-chaos-monkey"));
            Assert.All([service, LabTelemetry.SourceName, "chaos.experiment", "execute_tool ServiceNow.CreateIncident", result.Id],
                expected => Assert.Contains(expected, text));
            Assert.DoesNotContain(Definition.Scenario, text);
        }
    }
}
