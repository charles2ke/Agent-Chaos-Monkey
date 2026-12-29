using System.Diagnostics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ChaosMonkey.Api.Lab;

/// <summary>
/// Publishes finished Laboratory results as trace spans, so they sit beside the agent's own telemetry. Spans carry
/// identifiers, enumerations, counts and timings only: prose, payloads, side-effect identifiers, addresses, credentials
/// and injected markers stay in the evidence.
/// </summary>
public static class LabTelemetry
{
    public const string SourceName = "ChaosMonkey.Laboratory";
    private static readonly ActivitySource Source = new(SourceName);

    /// <summary>Exports the spans over OTLP, but only when the host configures an OTLP endpoint.</summary>
    public static void AddLabTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        var traces = configuration["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"];
        if (string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]) && string.IsNullOrWhiteSpace(traces)) return;
        // The exporter reads the general endpoint, protocol and headers itself, but not the address for traces only.
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("agent-chaos-monkey").AddEnvironmentVariableDetector())
            .WithTracing(tracing => tracing.AddSource(SourceName).AddOtlpExporter(options =>
            {
                if (!string.IsNullOrWhiteSpace(traces)) options.Endpoint = new Uri(traces);
            }));
    }

    /// <summary>Redacts configured credentials from span names and string attributes, records the result and returns it unchanged.</summary>
    public static LabResult Record(LabResult result, LabRedactor? redactor = null)
    {
        if (!Source.HasListeners()) return result;
        var caller = Activity.Current;
        // The web framework's request activity is neither exported nor sampled, so as a parent it would suppress these spans.
        Activity.Current = null;
        try
        {
            var definition = result.Definition;
            var runs = Schedule(result);
            var start = runs.Length > 0 ? runs.Select(r => r.Start).Min() : result.StartedAt;
            var end = runs.Length > 0 ? runs.Select(r => r.End).Max() : result.StartedAt;
            Emit("chaos.experiment", default, start,
                end, result.Outcome,
            redactor,
            [
                ("chaos.result.id", result.Id),
                ("chaos.experiment.name", definition.Name),
                ("chaos.execution_mode", definition.ExecutionMode),
                ("chaos.transport", definition.Transport),
                ("chaos.connector", definition.Connector),
                ("chaos.operation", definition.Operation),
                ("chaos.simulation", result.Runs.All(r => r.Simulation)),
                ("chaos.outcome", result.Outcome)
            ], root =>
            {
                foreach (var (run, start, end) in runs) EmitRun(root, definition, run, start, end, redactor);
            });
        }
        finally { Activity.Current = caller; }
        return result;
    }

    private static void EmitRun(ActivityContext root, ExperimentDefinition definition, LabRun run, DateTimeOffset start, DateTimeOffset end,
        LabRedactor? redactor) =>
        Emit("chaos.run", root, start, end, run.Outcome,
        redactor,
        [
            ("chaos.run.id", run.Id),
            ("chaos.run.label", run.Label),
            ("chaos.fault.modes", run.Faults.Select(f => f.Mode).Distinct().ToArray()),
            ("chaos.simulation", run.Simulation),
            ("chaos.outcome", run.Outcome),
            ("chaos.injected_delay_ms", run.InjectedDelayMs),
            ("chaos.tool_calls", run.Usage?.ToolCalls),
            ("chaos.usage.source", run.Usage?.Source),
            ("chaos.usage.input_tokens", run.Usage?.InputTokens),
            ("chaos.usage.output_tokens", run.Usage?.OutputTokens),
            ("chaos.usage.estimated_cost_usd", (double?)run.Usage?.EstimatedCostUsd)
        ], parent =>
        {
            foreach (var call in run.Trace)
            {
                var tool = $"{call.Connector}.{call.Operation}";
                // The status an agent saw may be simulated or injected; only an unaltered gateway answer is a real HTTP exchange.
                var http = call is { EvidenceSource: "gateway", FaultMode: null } ? call.StatusCode : null;
                Emit("execute_tool " + tool, parent, call.StartedAt, End(call), null, redactor,
                [
                    ("gen_ai.operation.name", "execute_tool"),
                    ("gen_ai.tool.name", tool),
                    ("http.response.status_code", http),
                    ("chaos.connector", call.Connector),
                    ("chaos.operation", call.Operation),
                    ("chaos.tool.status_code", call.StatusCode),
                    ("chaos.tool.succeeded", call.CompletionUnknown ? (bool?)null : call.Succeeded),
                    ("chaos.tool.completion_unknown", call.CompletionUnknown ? true : (bool?)null),
                    ("chaos.tool.invocation", call.Invocation),
                    ("chaos.tool.target_invocation", call.TargetInvocation),
                    ("chaos.fault.mode", call.FaultMode),
                    ("chaos.injected_delay_ms", call.InjectedDelayMs),
                    ("chaos.simulation", run.Simulation)
                ]);
            }
            // Assertions are judged once the run has ended, so they are points in time.
            // They keep the definition's order; emitted IDs are scrubbed with the other span attributes.
            foreach (var (assertion, source) in run.Assertions.Zip(definition.Assertions.Length > 0 ? definition.Assertions : EvidenceEvaluator.Defaults))
                Emit("chaos.assertion", parent, end, end, assertion.Outcome,
                redactor,
                [
                    ("chaos.assertion.id", source.Id),
                    ("chaos.assertion.kind", source.Kind),
                    ("chaos.assertion.severity", assertion.Severity),
                    ("chaos.outcome", assertion.Outcome)
                ]);
        });

    /// <summary>
    /// Evidence holds no start time per run. Runs are sequential, so each one is placed where the previous one ended and
    /// widened where needed to contain its measured tool calls.
    /// </summary>
    private static (LabRun Run, DateTimeOffset Start, DateTimeOffset End)[] Schedule(LabResult result)
    {
        var end = result.StartedAt;
        return result.Runs.Select(run =>
        {
            var start = run.Trace.Select(c => c.StartedAt).Append(end).Min();
            end = run.Trace.Select(End).Append(start.AddMilliseconds(run.AgentDurationMs)).Max();
            return (run, start, end);
        }).ToArray();
    }

    private static DateTimeOffset End(ToolCall call) => call.StartedAt.AddMilliseconds(call.DurationMs);

    private static void Emit(string name, ActivityContext parent, DateTimeOffset start, DateTimeOffset end, string? outcome,
        LabRedactor? redactor, (string Key, object? Value)[] attributes, Action<ActivityContext>? children = null)
    {
        using var span = Source.StartActivity(redactor?.Clean(name) ?? name, ActivityKind.Internal, parent, null, null, start);
        if (span is null) return; // Turned down by a sampler.
        // An attribute without a value is left out.
        foreach (var (key, value) in attributes)
        {
            var clean = value switch
            {
                string text when redactor is not null => redactor.Clean(text),
                string[] values when redactor is not null => values.Select(redactor.Clean).ToArray(),
                _ => value
            };
            span.SetTag(key, clean);
        }
        if (outcome == "fail") span.SetStatus(ActivityStatusCode.Error);
        children?.Invoke(span.Context);
        span.SetEndTime(end.UtcDateTime);
    }
}
