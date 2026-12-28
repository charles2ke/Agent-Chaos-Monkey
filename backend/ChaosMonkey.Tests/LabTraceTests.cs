using System.Net;
using System.Net.Http.Json;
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
        string connector = "ServiceNow", string operation = "CreateIncident") => new()
        {
            Connector = connector, Operation = operation, StatusCode = status, StartedAt = Start.AddSeconds(second), DurationMs = 200,
            SideEffectId = effect, LogicalOperationId = logical
        };

    /// <summary>One call per status, a second apart, all to the same tool.</summary>
    private static LabTrace Trace(params int?[] statuses) => With(statuses.Select((status, i) => Call(i, status)).ToArray());

    private static LabTrace With(params LabTraceCall[] calls) => new()
    {
        SchemaVersion = 1, Name = "Laptop ticket", Scenario = "Create a support ticket for my broken laptop",
        Response = "The ticket was created.", AgentVersion = "prod-7", Calls = calls
    };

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
}
