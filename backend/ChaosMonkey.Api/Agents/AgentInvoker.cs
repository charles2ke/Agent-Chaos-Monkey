using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChaosMonkey.Api.Chaos;
using ChaosMonkey.Api.Models;
using ChaosMonkey.Api.Lab;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Api.Agents;

/// <summary>Invokes the agent under test with the chaos-affected connector result.</summary>
public sealed class AgentInvoker
{
    public const string HttpClientName = "agent";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DemoAgent _demoAgent;
    private readonly ILogger<AgentInvoker> _logger;
    private readonly LabGatewayOptions _options;

    public AgentInvoker(IHttpClientFactory httpClientFactory, DemoAgent demoAgent, ILogger<AgentInvoker> logger,
        IOptions<LabGatewayOptions> options)
    {
        _httpClientFactory = httpClientFactory;
        _demoAgent = demoAgent;
        _logger = logger;
        _options = options.Value;
    }

    public static bool TryParseEndpoint(string? endpoint, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var parsed))
        {
            throw new ArgumentException("The agent endpoint must be an absolute URL.", nameof(endpoint));
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The agent endpoint must use http or https.", nameof(endpoint));
        }

        uri = parsed;
        return true;
    }

    public static bool TryParseEndpoint(string? endpoint, IEnumerable<string> allowedEndpoints, out Uri? uri)
    {
        if (!TryParseEndpoint(endpoint, out uri) || uri is null) return false;
        if (!LabValidation.SafeUrl(endpoint) ||
            !allowedEndpoints.Contains(endpoint!.Trim(), StringComparer.Ordinal))
            throw new ArgumentException("The agent endpoint must be an exact server-side allowlisted URL.", nameof(endpoint));
        return true;
    }

    public async Task<AgentInteraction> InvokeAsync(
        ExperimentRequest request,
        ChaosPlan plan,
        CancellationToken cancellationToken)
    {
        var payload = BuildPayload(request, plan);
        var stopwatch = Stopwatch.StartNew();
        if (plan.LatencyMs > 0)
        {
            await Task.Delay(plan.LatencyMs, cancellationToken).ConfigureAwait(false);
        }

        if (!TryParseEndpoint(request.AgentEndpoint, AgentProtocols.AllowedEndpoints(_options), out var uri) || uri is null)
        {
            var demo = _demoAgent.Respond(payload);
            stopwatch.Stop();
            return new AgentInteraction(true, 200, stopwatch.ElapsedMilliseconds, demo, null);
        }

        var profile = AgentProtocols.Find(_options, request.AgentEndpoint);
        try
        {
            if (profile is { Protocol: not AgentProtocols.ChaosMonkey })
            {
                var reply = await SendToProfileAsync(request, payload, profile, cancellationToken).ConfigureAwait(false);
                stopwatch.Stop();
                return new AgentInteraction(true, 200, stopwatch.ElapsedMilliseconds, reply, null);
            }

            using var client = _httpClientFactory.CreateClient(HttpClientName);
            using var message = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            AgentProtocols.ApplyHeaders(message, profile, request.AgentApiKey);

            using var response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            var redactor = new LabRedactor(AgentProtocols.Secrets(_options)
                .Append(request.AgentApiKey).Append(request.AgentApiKey?.Trim()));

            return new AgentInteraction(
                response.IsSuccessStatusCode,
                (int)response.StatusCode,
                stopwatch.ElapsedMilliseconds,
                redactor.Clean(body),
                null);
        }
        catch (AgentProtocolException ex)
        {
            // A provider-level failure says nothing about how the agent handles chaos, so it is not judged as a reply.
            stopwatch.Stop();
            return new AgentInteraction(false, (int?)ex.StatusCode, stopwatch.ElapsedMilliseconds, ex.Body ?? string.Empty, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            stopwatch.Stop();
            _logger.LogWarning(ex, "Agent under test could not be reached.");
            return new AgentInteraction(false, null, stopwatch.ElapsedMilliseconds, string.Empty,
                "The agent under test could not be reached or timed out.");
        }
    }

    /// <summary>
    /// Replays the chaos-affected connector result as a tool call the agent already made (or, for protocols without a
    /// hosted tool loop, as a tool result in the message) and normalizes the reply to the native JSON shape.
    /// </summary>
    private async Task<string> SendToProfileAsync(ExperimentRequest request, AgentPayload payload, AgentProfile profile,
        CancellationToken cancellationToken)
    {
        var redactor = new LabRedactor(AgentProtocols.Secrets(_options).Append(request.AgentApiKey?.Trim()));
        var tool = AgentConversation.CreateTools([(payload.Connector.Name, "")], [])[0];
        var output = new AgentToolOutput(JsonSerializer.Serialize(payload.Connector, JsonSerializerOptions.Web),
            payload.Connector.StatusCode >= 400);
        var conversation = new AgentConversation(_httpClientFactory, HttpClientName, profile, request.AgentApiKey, [tool],
            (_, _, _) => Task.FromResult(output), redactor, 3);
        var reply = await conversation.SendAsync(new AgentMessage(request.Scenario, request.Scenario,
            Guid.NewGuid().ToString("n"), payload, output.Content,
            new AgentToolSeed(tool, new JsonObject { ["request"] = request.Scenario }, output), Guid.NewGuid().ToString()),
            cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { reply = redactor.Clean(reply.Text), protocol = profile.Protocol, toolCalls = reply.ToolCalls });
    }

    private static AgentPayload BuildPayload(ExperimentRequest request, ChaosPlan plan) => new(
        request.Scenario,
        new ConnectorResult(
            string.IsNullOrWhiteSpace(request.ConnectorName) ? "connector" : request.ConnectorName.Trim(),
            plan.ConnectorStatusCode,
            plan.ConnectorBody,
            plan.ConnectorError));
}

public sealed record ConnectorResult(string Name, int StatusCode, string Body, string? Error);

public sealed record AgentPayload(string Scenario, ConnectorResult Connector);
