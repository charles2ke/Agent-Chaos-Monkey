using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Enterprise;
using Microsoft.AspNetCore.Mvc;

namespace ChaosMonkey.Api.Lab;

public static class LabEndpoints
{
    public static void AddLab(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<LabGatewayOptions>(configuration.GetSection("LabGateway"));
        foreach (var name in new[] { LabGateway.HttpClientName, LabRunner.AgentClientName })
        {
            services.AddHttpClient(name, client => client.Timeout = TimeSpan.FromSeconds(90))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false, UseProxy = false
                });
        }
        services.Configure<LabHistoryOptions>(configuration.GetSection("LabHistory"));
        services.AddSingleton<LabHistory>();
        services.AddLabConnectors();
        services.AddSingleton<LabGateway>();
        services.AddSingleton<LabRunner>();
    }

    public static void MapLab(this WebApplication app)
    {
        app.MapGet("/api/lab/capabilities", (LabGateway gateway) => Results.Ok(new
        {
            schemaVersion = 1,
            evaluator = new LabEvaluator(),
            executionModes = new[] { "single", "matrix", "sequence" },
            faultModes = LabValidation.Modes,
            probePacks = LabProbes.Packs,
            assertionKinds = LabValidation.AssertionKinds,
            gatewayEnabled = gateway.Options.Enabled,
            transports = new
            {
                simulation = true,
                gateway = gateway.Options.Enabled,
                directLine = gateway.Options.Enabled && DirectLineAdapter.ConfigurationErrors(gateway.Options.DirectLine).Length == 0
            },
            controlledDemoAvailable = true,
            agentEndpoints = AgentProtocols.AllowedEndpoints(gateway.Options).Where(LabValidation.SafeUrl),
            agentProtocols = AgentProtocols.All,
            // Connection details only; credentials, headers and prompts never leave the host.
            agents = gateway.Options.Agents.Where(a => LabValidation.SafeUrl(a.Endpoint))
                .Select(a => (Profile: a, Errors: AgentProtocols.EndpointErrors(gateway.Options, a.Endpoint)))
                .Select(x => new
                {
                    endpoint = x.Profile.Endpoint,
                    name = string.IsNullOrWhiteSpace(x.Profile.Name) ? x.Profile.Endpoint : x.Profile.Name,
                    protocol = x.Profile.Protocol,
                    model = AgentProtocols.HostsToolLoop(x.Profile.Protocol) ? x.Profile.Model : null,
                    toolLoop = AgentProtocols.HostsToolLoop(x.Profile.Protocol),
                    hostCredential = !string.IsNullOrEmpty(x.Profile.ApiKey),
                    ready = x.Errors.Length == 0,
                    errors = x.Errors
                }),
            operations = gateway.Options.Operations.Select(o => new { o.Connector, o.Operation }),
            limits = new { maxCallsPerRun = 32, maxRunSeconds = 90, maxFaults = 20, maxTurns = 10, maxSuiteTests = 20 },
            gatewayProtocol = new
            {
                method = "POST",
                authorizationScheme = "Bearer",
                authorizationHeader = "Authorization",
                body = new { sessionId = "<provided session>", connector = "<provided connector>", operation = "<provided operation>", arguments = new { } },
                streaming = new
                {
                    serverSentEvents = "Send Accept: text/event-stream. A successful response arrives as chunk events and one end event; a failed response stays JSON.",
                    webSocket = "Open the same URL as a WebSocket with the same Authorization header and send one body object per text message."
                },
                notes = "Callback URL and capability are supplied only to an allowlisted agent. No caller URLs or credentials are accepted. Completion evidence stops when the agent response ends."
            }
        }));

        app.MapPost("/api/lab/run", async (LabRequest request, LabRunner runner, LabHistory history, HttpContext http, CancellationToken token) =>
        {
            var errors = runner.Validate(request);
            if (errors.Length > 0) return Results.BadRequest(new { errors });
            try { return Results.Ok(history.Record(await runner.RunAsync(request, token), http.Caller())); }
            catch (InvalidOperationException) { return Results.Problem("Laboratory run capacity exceeded or run ended.", statusCode: 409); }
        }).WithMetadata(new RequestSizeLimitAttribute(262144));

        app.MapPost("/api/lab/suite", async (LabSuiteRequest request, LabRunner runner, LabHistory history, HttpContext http, CancellationToken token) =>
        {
            if (request.Tests is null || request.Tests.Length is < 1 or > 20 || request.Tests.Any(t => t is null))
                return Results.BadRequest(new { errors = new[] { "A suite requires 1..20 saved tests." } });
            var errors = request.Tests.SelectMany((t, i) => runner.Validate(new(t.Definition)).Select(e => $"tests[{i}]: {e}")).ToArray();
            if (errors.Length > 0) return Results.BadRequest(new { errors });
            var results = new List<LabResult>();
            foreach (var test in request.Tests) results.Add(history.Record(await runner.RunAsync(new(test.Definition), token), http.Caller()));
            return Results.Ok(new LabSuiteResult(results.ToArray(), EvidenceEvaluator.Aggregate(results.Select(r => r.Outcome))));
        }).WithMetadata(new RequestSizeLimitAttribute(1048576));

        app.MapLabHistory();
        app.MapLabConnectors();
        app.MapLabTraces();
        app.MapLabCallback();
    }
}
