using System.Text.Json.Serialization;
using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Chaos;
using ChaosMonkey.Api.Enterprise;
using ChaosMonkey.Api.Evaluation;
using ChaosMonkey.Api.Experiments;
using ChaosMonkey.Api.Models;
using ChaosMonkey.Api.Lab;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<LlmOptions>(builder.Configuration.GetSection(LlmOptions.SectionName));
builder.Services.PostConfigure<LlmOptions>(options =>
{
    // The Azure provider authenticates with Entra ID, so an ambient key is never picked up for it.
    options.ApiKey = options.IsAzure
        ? null
        : options.ApiKey ?? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
                         ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddHttpClient(AgentInvoker.HttpClientName,
    client => client.Timeout = TimeSpan.FromMinutes(3))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        UseProxy = false
    });
builder.Services.AddHttpClient(LlmEvaluator.HttpClientName);
builder.Services.AddLab(builder.Configuration);
builder.Services.AddEnterprise(builder.Configuration);

builder.Services.AddSingleton<ChaosEngine>();
builder.Services.AddSingleton<DemoAgent>();
builder.Services.AddSingleton<AgentInvoker>();
builder.Services.AddSingleton<HeuristicEvaluator>();
builder.Services.AddSingleton<IEvaluatorCredential, EntraIdEvaluatorCredential>();
builder.Services.AddSingleton<IResilienceEvaluator, LlmEvaluator>();
builder.Services.AddSingleton<ExperimentRunner>();

const string corsPolicy = "chaos-ui";
builder.Services.AddCors(options => options.AddPolicy(corsPolicy, policy => policy
    .WithOrigins(builder.Configuration.GetSection("AllowedOrigins").Get<string[]>()
                 ?? ["http://localhost:5173", "http://127.0.0.1:5173"])
    .AllowAnyHeader()
    .AllowAnyMethod()));

var app = builder.Build();

app.UseEnterpriseHeaders();
app.UseCors(corsPolicy);
app.UseRateLimiter();
app.UseEnterpriseKeyGate();
app.MapLab();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

// Readiness reports the configuration an operator needs before routing traffic at the instance.
app.MapGet("/api/health/ready", (
    IOptions<LlmOptions> llm,
    IOptions<LabGatewayOptions> gateway,
    IOptions<EnterpriseOptions> enterprise) => Results.Ok(new
{
    status = "ready",
    evaluator = llm.Value.IsConfigured ? "configured" : "heuristic-only",
    gatewayEnabled = gateway.Value.Enabled,
    apiKeyRequired = enterprise.Value.RequiresApiKey,
    rateLimited = enterprise.Value.RateLimitEnabled
}));

app.MapGet("/api/chaos-modes", () => Results.Ok(ChaosModeCatalog.All));

app.MapGet("/api/evaluator", (IOptions<LlmOptions> options) => Results.Ok(new
{
    provider = options.Value.Provider,
    model = options.Value.IsAzure ? options.Value.DeploymentOrModel : options.Value.Model,
    configured = options.Value.IsConfigured,
    // Reported so a reviewer can confirm that no key is in play for the Azure provider.
    authentication = options.Value.IsAzure ? "entra-id" : "api-key"
}));

app.MapPost("/api/demo-agent", (AgentPayload payload, DemoAgent agent) =>
    Results.Content(agent.Respond(payload), "application/json"));

app.MapPost("/api/experiments", async (
    ExperimentRequest request,
    ExperimentRunner runner,
    IOptions<LabGatewayOptions> gatewayOptions,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Scenario))
    {
        return Results.BadRequest(new { error = "A scenario is required." });
    }

    try
    {
        AgentInvoker.TryParseEndpoint(request.AgentEndpoint, AgentProtocols.AllowedEndpoints(gatewayOptions.Value), out _);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    var profileErrors = AgentProtocols.EndpointErrors(gatewayOptions.Value, request.AgentEndpoint);
    if (profileErrors.Length > 0)
    {
        return Results.BadRequest(new { error = string.Join(" ", profileErrors) });
    }

    var result = await runner.RunAsync(request, cancellationToken).ConfigureAwait(false);
    return Results.Ok(result);
});

app.Run();

/// <summary>Exposed so tests can bootstrap the API host.</summary>
public partial class Program;
