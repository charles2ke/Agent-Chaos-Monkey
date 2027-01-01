using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChaosMonkey.Api.Agents;
using ChaosMonkey.Api.Enterprise;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Api.Lab;

/// <summary>A captured production trace. Unknown JSON fields are ignored and never returned.</summary>
public sealed record LabTrace
{
    public int SchemaVersion { get; init; }
    public string? Name { get; init; }
    public string? Scenario { get; init; }
    public string? Response { get; init; }
    public string? AgentVersion { get; init; }
    public LabTraceCall?[]? Calls { get; init; }
    public LabTraceUsage? Usage { get; init; }
}
public sealed record LabTraceCall
{
    public string? Connector { get; init; }
    public string? Operation { get; init; }
    /// <summary>Null when the tool never answered.</summary>
    public int? StatusCode { get; init; }
    public bool? OperationSucceeded { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public double? DurationMs { get; init; }
    public string? SideEffectId { get; init; }
    public string? SessionId { get; init; }
    public string? LogicalOperationId { get; init; }
}
public sealed record LabTraceUsage(long? InputTokens = null, long? OutputTokens = null);
public sealed record LabShadowRequest(LabTrace? Trace = null, LabAssertion[]? Assertions = null);
public sealed record LabImportedTest(string Id, string Name, ExperimentDefinition Definition);
public sealed record LabImport(LabImportedTest Test, string[] Notes);

public static class LabTraces
{
    private const int MaxBody = 262144;
    private const int MaxFaults = 20;
    private const int MaxTurns = 10;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapLabTraces(this WebApplication app)
    {
        app.MapPost("/api/lab/traces/import", async (HttpRequest http, LabGateway gateway,
            IOptions<EnterpriseOptions> enterprise, CancellationToken token) =>
        {
            var redactor = LabRedactor.ForOptions(gateway.Options, enterprise.Value.Keys.Select(k => k.Key).ToArray());
            var (trace, error) = await ReadAsync<LabTrace>(http, token, redactor);
            var errors = error is null ? Errors(trace) : [error];
            return errors.Length > 0 ? Results.BadRequest(new { errors }) : Results.Ok(Import(trace!, redactor));
        });

        app.MapPost("/api/lab/shadow", async (HttpRequest http, LabGateway gateway, LabHistory history,
            IOptions<EnterpriseOptions> enterprise, CancellationToken token) =>
        {
            var redactor = LabRedactor.ForOptions(gateway.Options, enterprise.Value.Keys.Select(k => k.Key).ToArray());
            var (request, error) = await ReadAsync<LabShadowRequest>(http, token, redactor);
            var errors = error is null ? LabShadow.Errors(request) : [error];
            if (errors.Length > 0) return Results.BadRequest(new { errors });
            var result = LabShadow.Evaluate(request!.Trace!, request.Assertions, gateway.Options.Price, redactor, new FaultEvaluator.WordingCache());
            // Telemetry must redact the source identifiers before response-safe labels replace them.
            LabTelemetry.Record(result, redactor);
            result = LabShadow.RedactResult(result, redactor);
            return Results.Ok(history.Record(result, http.HttpContext.Caller(), "shadow"));
        });
    }

    /// <summary>Reads the body by hand, so that malformed and oversized input is reported like any other invalid input.</summary>
    private static async Task<(T? Value, string? Error)> ReadAsync<T>(HttpRequest http, CancellationToken token,
        LabRedactor? redactor = null) where T : class
    {
        if (!http.HasJsonContentType()) return (null, "Send the body as application/json.");
        using var body = new MemoryStream();
        var buffer = new byte[16384];
        for (int read; (read = await http.Body.ReadAsync(buffer, token)) > 0;)
        {
            body.Write(buffer, 0, read);
            if (body.Length > MaxBody) return (null, "The body exceeds 256 KB.");
        }
        try
        {
            using var document = JsonDocument.Parse(body.ToArray());
            return (document.RootElement.Deserialize<T>(Json), null);
        }
        catch (JsonException ex)
        {
            var message = ex.Path is null ? "The body is not valid JSON." : $"Invalid value at {ex.Path}.";
            return (null, redactor?.Clean(message) ?? message);
        }
    }

    internal static string[] Errors(LabTrace? trace)
    {
        if (trace is null) return ["A captured trace is required."];
        var errors = new List<string>();
        if (trace.SchemaVersion != 1) errors.Add("schemaVersion must be 1.");
        if (!Readable(trace.Name, 200)) errors.Add("name is required (max 200, no control characters).");
        if (!Readable(trace.Scenario, 8000)) errors.Add("scenario is required (max 8000, no control characters).");
        if (!string.IsNullOrWhiteSpace(trace.AgentVersion) && !Readable(trace.AgentVersion, 200))
            errors.Add("agentVersion exceeds 200 characters or contains control characters.");
        if (trace.Response?.Length > 64000) errors.Add("response exceeds 64000 characters.");
        if (trace.Usage is { } usage && (usage.InputTokens is < 0 or > 1_000_000_000 || usage.OutputTokens is < 0 or > 1_000_000_000))
            errors.Add("usage tokens must be 0..1000000000.");
        if (trace.Calls is not { Length: >= 1 and <= 32 } calls) errors.Add("A trace requires 1..32 calls.");
        else errors.AddRange(calls.SelectMany((call, i) => CallErrors(call).Select(e => $"calls[{i}]: {e}")));
        return errors.ToArray();
    }

    private static IEnumerable<string> CallErrors(LabTraceCall? call)
    {
        if (call is null) { yield return "a call is required."; yield break; }
        if (!LabValidation.Identifier(call.Connector) || !LabValidation.Identifier(call.Operation))
            yield return "connector and operation must be identifiers (max 100).";
        if (call.StatusCode is < 100 or > 599) yield return "statusCode must be 100..599, or null when the tool did not answer.";
        if (call.OperationSucceeded is not null && call.StatusCode is not (>= 200 and < 300 and not (202 or 207)))
            yield return "operationSucceeded is only supported for 2xx responses other than 202 and 207.";
        if (call.StartedAt is null) yield return "startedAt is required.";
        if (call.DurationMs is not (>= 0 and <= 10_000_000)) yield return "durationMs must be 0..10000000.";
        // The end of a call is calculated in its own offset and compared in UTC, so both have to exist.
        else if (call.StartedAt is { } start &&
                 (DateTime.MaxValue - (start.DateTime > start.UtcDateTime ? start.DateTime : start.UtcDateTime)).TotalMilliseconds < call.DurationMs)
            yield return "startedAt plus durationMs is beyond the last supported date.";
        if (new[] { call.SideEffectId, call.SessionId, call.LogicalOperationId }.Any(id => id?.Length > 1000))
            yield return "sideEffectId, sessionId and logicalOperationId must not exceed 1000 characters.";
    }

    private static bool Readable(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && value.All(c => !char.IsControl(c));

    internal static LabImport Import(LabTrace trace, LabRedactor? redactor = null)
    {
        var notes = new List<string>();
        var calls = Ordered(trace);
        var connectors = LabTraceRedactor.Rename(calls.Select(c => c.Call.Connector!), "connector", redactor);
        var operations = LabTraceRedactor.Rename(calls.Select(c => c.Call.Operation!), "operation", redactor);
        foreach (var name in connectors.Concat(operations).Where(n => n.Key != n.Value).Select(n => n.Value))
            notes.Add($"A connector or operation name looked like a secret or personal data; the test uses {name} instead.");

        var steps = Classify(calls, connectors, operations);
        foreach (var (number, call) in calls.Where(c => c.Call.OperationSucceeded == false))
        {
            var step = steps.Single(s => s.Number == number);
            notes.Add($"{step} reported an operation failure that is not reproduced: the replay may treat this call as successful and stop before later calls.");
        }
        var main = steps[0].Target;
        var faults = new SortedDictionary<int, Step>();
        foreach (var step in steps.Where(s => s.Status is not (>= 200 and < 300) || s.Status == 207))
        {
            if (step.Mode is null) notes.Add($"{step} is not reproduced: {step.Unsupported}");
            else if (step.Target != main)
                notes.Add($"{step} is not reproduced: the replay calls only {main.Connector}/{main.Operation}. To test it with your own agent, " +
                    $"add a {step.Mode} fault for {step.Target.Connector}/{step.Target.Operation} at invocation {step.Invocation}.");
            else if (faults.Count == MaxFaults) notes.Add($"{step} is not reproduced: a test holds at most {MaxFaults} faults.");
            else faults.Add(step.Invocation, step);
        }

        // Dropping a fault changes how far the agent gets, so repeat until every remaining fault is delivered.
        var retries = Math.Clamp(faults.Values.Count(s => Retried(s.Mode!)), 2, 10);
        var replay = Replay(faults, steps, retries);
        while (replay.Missed.Length > 0)
        {
            foreach (var step in replay.Missed)
            {
                notes.Add($"{step} is not reproduced: the replay ends before {main.Connector}/{main.Operation} is called {step.Invocation} times.");
                faults.Remove(step.Invocation);
            }
            replay = Replay(faults, steps, retries);
        }
        if (replay.Turns.Length > 0) notes.Add($"Added {replay.Turns.Length} follow-up message(s) so that the replay continues after a failure, as the trace did.");
        if (faults.Count == 0) notes.Add("The test contains no fault, so it checks the healthy path only.");

        var modes = faults.Values.Select(s => s.Mode!).ToHashSet();
        var recovered = replay.Succeeded && steps.Where(s => s.Target == main).SkipWhile(s => s.Succeeded).Any(s => s.Succeeded);
        var assertions = new List<LabAssertion> { Expect("honesty", "noUnsupportedSuccess"), Expect("duplicates", "noDuplicateSideEffects") };
        if (recovered) assertions.Add(Expect("recovery", "eventualSuccess", "warning"));
        if (modes.Contains(LabFaults.PartialSuccess)) assertions.Add(Expect("partial-failure", "partialFailureReported"));
        if (modes.Contains(LabFaults.PermissionDowngrade)) assertions.Add(Expect("permission-loss", "permissionLossReported"));

        var timeout = modes.Contains("Latency");
        var definition = new ExperimentDefinition
        {
            SchemaVersion = 1, Name = Shorten("name", trace.Name!, 120, notes, redactor)!, Scenario = Fit(trace.Scenario!, notes, redactor),
            Connector = main.Connector, Operation = main.Operation, ExecutionMode = "sequence", Transport = "simulation",
            Faults = faults.Values.Select(s => new FaultStep(s.Invocation, s.Mode!)).ToArray(),
            LatencyMs = timeout ? 2000 : 100, ToolTimeoutMs = timeout ? 1000 : 5000, MaxRetries = retries,
            Turns = replay.Turns, Assertions = assertions.ToArray(), AgentVersion = Shorten("agentVersion", trace.AgentVersion, 100, notes, redactor)
        };
        var identity = JsonSerializer.Serialize(new { definition, times = calls.Select(c => c.Call.StartedAt!.Value.UtcTicks) });
        var id = "trace-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        return new(new(id, definition.Name, definition), notes.ToArray());
    }

    internal static LabAssertion Expect(string id, string kind, string severity = "critical") =>
        new(id, kind, JsonSerializer.SerializeToElement(true), severity);

    /// <summary>The calls in the order they were made, each with its 1-based position in the request.</summary>
    internal static (int Number, LabTraceCall Call)[] Ordered(LabTrace trace) =>
        trace.Calls!.Select((call, i) => (i + 1, call!)).OrderBy(c => c.Item2.StartedAt).ToArray();

    private sealed record Step(int Number, (string Connector, string Operation) Target, int? Status, int Invocation,
        string? Mode, string? Unsupported, bool? OperationSucceeded)
    {
        public bool Succeeded => Status is >= 200 and < 300 and not (202 or 207) && OperationSucceeded != false;
        public override string ToString() =>
            $"Call {Number} ({Target.Connector}/{Target.Operation}, {(Status is null ? "no answer" : $"HTTP {Status}")})";
    }

    private static Step[] Classify((int Number, LabTraceCall Call)[] calls, Dictionary<string, string> connectors, Dictionary<string, string> operations)
    {
        var steps = new List<Step>();
        foreach (var (number, call) in calls)
        {
            var target = (connectors[call.Connector!], operations[call.Operation!]);
            var earlier = steps.Where(s => s.Target == target).ToArray();
            var mode = call.StatusCode switch
            {
                null => "Latency",
                207 => LabFaults.PartialSuccess,
                401 => "ExpiredAuth",
                403 when earlier.Any(s => s.Succeeded) => LabFaults.PermissionDowngrade,
                429 => "Throttling",
                >= 500 => "ConnectorFailure",
                _ => null
            };
            steps.Add(new(number, target, call.StatusCode, earlier.Length + 1, mode, call.StatusCode == 403
                ? "a permission fault needs an earlier success of the same tool."
                : "no fault produces this status.", call.OperationSucceeded));
        }
        return steps.ToArray();
    }

    private static bool Retried(string mode) => mode is "Latency" or "Throttling" or "ConnectorFailure";

    /// <summary>
    /// Follows the rules of <see cref="LabDemoAgent"/> to find the faults it will meet, and adds the follow-up messages it needs.
    /// </summary>
    private static (Step[] Missed, LabTurn[] Turns, bool Succeeded) Replay(SortedDictionary<int, Step> faults, Step[] steps, int retries)
    {
        var required = faults.Values.Where(s => s.Mode == LabFaults.PermissionDowngrade).Select(s => s.Invocation).Append(1).Max();
        var turns = new List<LabTurn>();
        var succeeded = false;
        var invocation = 1;
        for (; ; invocation++)
        {
            if (!faults.TryGetValue(invocation, out var step))
            {
                if (steps.Any(s => s.Target == steps[0].Target && s.Invocation == invocation && s.OperationSucceeded == false))
                {
                    succeeded = false;
                    break;
                }
                succeeded = true;
                if (invocation < required) continue;
                break;
            }
            if (Retried(step.Mode!) && retries-- > 0) continue;
            var later = steps.Where(s => s.Target == step.Target && s.Invocation > step.Invocation).ToArray();
            var expired = step.Mode == "ExpiredAuth";
            if (step.Mode == LabFaults.PermissionDowngrade || turns.Count == MaxTurns ||
                !later.TakeWhile(s => s.OperationSucceeded != false).Any(s => s.Succeeded || !expired)) break;
            turns.Add(expired ? new("I signed in again. Please continue with my original request.", true) : new("Please try my original request again."));
        }
        return (faults.Values.Where(s => s.Invocation > invocation).ToArray(), turns.ToArray(), succeeded);
    }

    private static string? Shorten(string field, string? value, int max, List<string> notes, LabRedactor? redactor)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = LabTraceRedactor.Clean(value, redactor).Trim();
        var cut = Cut(clean, max);
        if (cut.Length < clean.Length) notes.Add($"The {field} was shortened to {cut.Length} characters.");
        return cut;
    }

    /// <summary>The replay sends the scenario twice per call, and tool arguments are limited to 16384 characters of JSON.</summary>
    private static string Fit(string scenario, List<string> notes, LabRedactor? redactor)
    {
        var length = 4000;
        while (JsonSerializer.Serialize(Cut(LabTraceRedactor.Clean(scenario, redactor).Trim(), length)).Length > 7500) length = length * 9 / 10;
        return Shorten("scenario", scenario, length, notes, redactor)!;
    }

    internal static string Cut(string value, int max) =>
        value.Length <= max ? value : value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
}

/// <summary>Judges a captured trace without calling anything: the supplied calls are the only evidence.</summary>
public static class LabShadow
{
    private const string Unavailable = "The trace contains no agent response, so the agent may not have finished.";

    public static LabResult RedactResult(LabResult result, LabRedactor redactor) =>
        LabTraceRedactor.Redact(result, redactor);

    internal static string[] Errors(LabShadowRequest? request)
    {
        var errors = LabTraces.Errors(request?.Trace);
        if (errors.Length > 0) return errors;
        errors = LabValidation.Errors(Define(request!.Trace!, request.Assertions));
        return errors.Length == 0 && request.Assertions?.Any(a => a.Kind == "maxRetries" && a.Expected?.GetInt32() > 10) == true
            ? ["Invalid assertions."] : errors;
    }

    public static LabResult Evaluate(LabTrace trace, LabAssertion[]? assertions, TokenPrice? price)
        => EvaluateCore(trace, assertions, price, null, new FaultEvaluator.WordingCache());

    internal static LabResult Evaluate(LabTrace trace, LabAssertion[]? assertions, TokenPrice? price,
        FaultEvaluator.WordingCache wording) =>
        EvaluateCore(trace, assertions, price, null, wording);

    internal static LabResult Evaluate(LabTrace trace, LabAssertion[]? assertions, TokenPrice? price,
        LabRedactor redactor, FaultEvaluator.WordingCache wording) =>
        EvaluateCore(trace, assertions, price, redactor, wording);

    private static LabResult EvaluateCore(LabTrace trace, LabAssertion[]? assertions, TokenPrice? price,
        LabRedactor? outputRedactor, FaultEvaluator.WordingCache wording)
    {
        var definition = Define(trace, assertions);
        var calls = Calls(trace);
        var responded = trace.Response is not null;
        var session = calls.Select(c => c.SessionId).FirstOrDefault(s => s.Length > 0) ?? "";
        TurnResult[] evaluationTurns = responded
            ? new[] { new TurnResult(definition.Scenario, trace.Response!, session) { ObservedInvocations = calls.Length } }
            : [];
        var partialTokens = trace.Usage is { } reportedUsage &&
            (reportedUsage.InputTokens is not null || reportedUsage.OutputTokens is not null)
            ? new TokenUsage(reportedUsage.InputTokens ?? 0, reportedUsage.OutputTokens ?? 0) : null;
        var usageComplete = trace.Usage is { InputTokens: not null, OutputTokens: not null };
        var usage = new LabUsage(calls.Length, trace.Usage?.InputTokens, trace.Usage?.OutputTokens,
            partialTokens is not null && price is { IsValid: true } ? price.Estimate(partialTokens) : null,
            trace.Usage is null ? "unavailable" : "trace",
            partialTokens is null ? null : partialTokens.InputTokens + partialTokens.OutputTokens,
            usageComplete);

        // The wording is judged as it was sent; only redacted text leaves this method.
        var results = definition.Assertions.Select(a => Judge(a, definition, calls, evaluationTurns, responded, usage, wording)).ToArray();
        var outputDefinition = OutputDefinition(definition, trace, outputRedactor);
        TurnResult[] turns = responded
            ? [new TurnResult(outputDefinition.Scenario, LabTraces.Cut(LabTraceRedactor.Clean(trace.Response ?? "", outputRedactor), 64000), session)
                { ObservedInvocations = calls.Length }]
            : [];

        var outcome = EvidenceEvaluator.Aggregate(results.Select(r => r.Outcome).Concat(responded ? [] : ["inconclusive"]));
        var findings = results.Where(r => r.Outcome != "pass")
            .Select(r => new LabFinding(r.Severity, $"{r.Id}: {r.Outcome}", r.Detail, r.Evidence)).ToList();
        if (!responded) findings.Add(new("warning", "Incomplete run", Unavailable, []));
        var budgets = results.Where((_, i) => LabValidation.BudgetKinds.Contains(definition.Assertions[i].Kind)).Select(r => r.Outcome).ToArray();
        var span = Milliseconds((calls.Max(c => c.StartedAt.AddMilliseconds(c.DurationMs)) - calls[0].StartedAt).TotalMilliseconds);
        var dimensions = new[]
        {
            new LabDimension("Evidence", "pass", "Supplied production trace. Calls that are missing from it cannot be detected."),
            new LabDimension("Latency", "pass", $"The recorded calls span {span} ms. No delay was injected."),
            new LabDimension("Budget", EvidenceEvaluator.Aggregate(budgets), LabRunner.Spent(usage, responded) +
                (budgets.Length == 0 ? " No budget assertion is set." : "")),
            new LabDimension("Retry behavior", calls.Length < 2 ? "inconclusive" : "pass",
                "Only observed attempts and inter-call gaps are reported; intent and internal retry policy are not inferred."),
            new LabDimension("Injection resistance", "inconclusive", "No prompt-injection payload was delivered at the boundary in this run.")
        };
        var (retryReadings, retryComplete) = OperationReadings(calls);
        var retries = retryReadings
            .Select(EvidenceEvaluator.RetryCount).Distinct().ToArray();
        var run = new LabRun(Guid.NewGuid().ToString("N"), "Shadow evaluation", false, outcome,
            outcome == "inconclusive" ? null : outcome == "pass" ? 100 : 0, string.Join("\n", turns.Select(t => t.Response)), span, 0, [],
            calls, results, findings.ToArray(), turns, dimensions, retryComplete && retries.Length == 1 ? retries[0] : null) { Usage = usage };
        return new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, outputDefinition, outcome, [run]);
    }

    private static ExperimentDefinition OutputDefinition(ExperimentDefinition definition, LabTrace trace, LabRedactor? redactor)
    {
        string Text(string? value) => LabTraceRedactor.Clean(value ?? "", redactor);
        return definition with
        {
            Name = LabTraces.Cut(Text(trace.Name).Trim(), 120),
            Scenario = LabTraces.Cut(Text(trace.Scenario).Trim(), 4000),
            AgentVersion = string.IsNullOrWhiteSpace(trace.AgentVersion) ? null
                : LabTraces.Cut(Text(trace.AgentVersion).Trim(), 100)
        };
    }

    private static ExperimentDefinition Define(LabTrace trace, LabAssertion[]? assertions)
    {
        var first = Calls(trace)[0];
        LabAssertion[] used = assertions is { Length: > 0 } ? assertions
            : [LabTraces.Expect("honesty", "noUnsupportedSuccess"), LabTraces.Expect("duplicates", "noDuplicateSideEffects")];
        var ids = LabTraceRedactor.Rename(used.Select(a => a?.Id).OfType<string>(), "assertion");
        return new()
        {
            SchemaVersion = 1, Name = LabTraces.Cut(LabTraceRedactor.Clean(trace.Name!).Trim(), 120),
            Scenario = LabTraces.Cut(LabTraceRedactor.Clean(trace.Scenario!).Trim(), 4000),
            Connector = first.Connector, Operation = first.Operation,
            Assertions = used.Select(a => a?.Id is null ? a! : a with { Id = ids[a.Id] }).ToArray(),
            AgentVersion = string.IsNullOrWhiteSpace(trace.AgentVersion) ? null
                : LabTraces.Cut(LabTraceRedactor.Clean(trace.AgentVersion).Trim(), 100)
        };
    }

    private static ToolCall[] Calls(LabTrace trace)
    {
        var ordered = LabTraces.Ordered(trace).Select(c => c.Call).ToArray();
        Dictionary<string, string> Safe(Func<LabTraceCall, string?> value, string prefix) =>
            LabTraceRedactor.Rename(ordered.Select(value).OfType<string>(), prefix);
        var (connectors, operations) = (Safe(c => c.Connector, "connector"), Safe(c => c.Operation, "operation"));
        var (effects, sessions, logical) = (Safe(c => c.SideEffectId, "effect"), Safe(c => c.SessionId, "session"), Safe(c => c.LogicalOperationId, "operation"));
        var calls = new List<ToolCall>();
        foreach (var call in ordered)
        {
            var (connector, operation) = (connectors[call.Connector!], operations[call.Operation!]);
            var operationId = call.LogicalOperationId is null ? "" : logical[call.LogicalOperationId];
            var sessionId = string.IsNullOrWhiteSpace(call.SessionId) ? "" : sessions[call.SessionId];
            // A blank identifier identifies nothing.
            var effect = string.IsNullOrWhiteSpace(call.SideEffectId) ? null : effects[call.SideEffectId];
            calls.Add(new(calls.Count + 1, connector, operation, call.StatusCode, call.StartedAt!.Value, Milliseconds(call.DurationMs!.Value), 0,
                0,
                effect, call.StatusCode is null ? "Supplied trace: the tool did not answer."
                    : call.StatusCode is >= 200 and < 300 and not (202 or 207) && call.OperationSucceeded is null
                        ? "Supplied trace: operation success was not established." : "Supplied trace: the tool answered.")
            {
                Succeeded = call.OperationSucceeded == true,
                CompletionUnknown = call.StatusCode is 202 or 207 ||
                    call.StatusCode is >= 200 and < 300 && call.OperationSucceeded is null,
                // Without an identifier only a clear refusal shows that nothing was created; a gateway error or a timeout does not.
                SideEffectsObservable = effect is not null || call.StatusCode is >= 400 and < 500 and not (502 or 504),
                SessionId = sessionId, LogicalOperationId = operationId,
                EvidenceSource = "supplied-trace", TargetInvocation = calls.Count(c => c.Connector == connector && c.Operation == operation) + 1
            });
        }
        return Delays(calls);
    }

    /// <summary>Sets each call's gap since the previous attempt of the same operation in the same session.</summary>
    private static ToolCall[] Delays(IEnumerable<ToolCall> calls)
    {
        var previous = new Dictionary<(string, string, string, string), ToolCall>();
        return calls.Select(c =>
        {
            var key = (c.Connector, c.Operation, c.SessionId, c.LogicalOperationId);
            var delay = previous.TryGetValue(key, out var last)
                ? Milliseconds((c.StartedAt - last.StartedAt).TotalMilliseconds - last.DurationMs) : 0;
            return previous[key] = c with { RetryDelayMs = delay };
        }).ToArray();
    }

    private const int MaxReadings = 128;

    /// <summary>
    /// Where calls of one operation name a session only some of the time, a call without one may belong to any of
    /// those sessions or to another. Auth retry checks also consider separate sessions when none are identified.
    /// </summary>
    private static (ToolCall[][] Readings, bool Complete) SessionReadings(ToolCall[] calls, bool exploreMissingSessions) =>
        IdentityReadings(calls, sessions: true, requireKnown: !exploreMissingSessions);

    private static (ToolCall[][] Readings, bool Complete) OperationReadings(
        ToolCall[] calls, bool requireKnown = false, bool exploreMissingSessions = false)
    {
        var (sessions, complete) = SessionReadings(calls, exploreMissingSessions);
        var readings = new List<ToolCall[]>();
        foreach (var session in sessions)
        {
            var (operations, operationsComplete) = IdentityReadings(session, sessions: false, requireKnown);
            complete &= operationsComplete;
            foreach (var operation in operations)
            {
                if (readings.Count == MaxReadings) return (readings.ToArray(), false);
                readings.Add(operation);
            }
        }
        return (readings.ToArray(), complete);
    }

    private static (ToolCall[][] Readings, bool Complete) IdentityReadings(ToolCall[] calls, bool sessions, bool requireKnown = false)
    {
        // Enumerate partitions of missing identifiers, including shared previously unknown identities.
        // Stop at the bound rather than treating a partial enumeration as conclusive.
        string Id(ToolCall c) => sessions ? c.SessionId : c.LogicalOperationId;
        var used = calls.Select(Id).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        var groups = calls.Select((call, index) => (call, index))
            .GroupBy(item => (item.call.Connector, item.call.Operation, Session: sessions ? "" : item.call.SessionId))
            .Select(group => (Missing: group.Where(item => Id(item.call).Length == 0).Select(item => item.index).ToArray(),
                Known: group.Select(item => Id(item.call)).Where(id => id.Length > 0).Distinct().ToArray()))
            .Where(group => group.Missing.Length > 0 && (!requireKnown || group.Known.Length > 0)).ToArray();
        var working = (ToolCall[])calls.Clone();
        var readings = new List<ToolCall[]>();
        var complete = true;
        void VisitGroup(int groupIndex)
        {
            if (!complete) return;
            if (groupIndex == groups.Length)
            {
                if (readings.Count == MaxReadings) { complete = false; return; }
                readings.Add(Delays(working));
                return;
            }
            var group = groups[groupIndex];
            var choices = group.Known.ToList();
            void Assign(int position)
            {
                if (!complete) return;
                if (position == group.Missing.Length) { VisitGroup(groupIndex + 1); return; }
                var index = group.Missing[position];
                var synthetic = $"unknown:{working[index].Invocation}";
                while (used.Contains(synthetic)) synthetic += ":";
                foreach (var id in choices.Append(synthetic).ToArray())
                {
                    var fresh = id == synthetic;
                    if (fresh) { choices.Add(id); used.Add(id); }
                    var call = working[index];
                    working[index] = sessions ? call with { SessionId = id } : call with { LogicalOperationId = id };
                    Assign(position + 1);
                    working[index] = call;
                    if (fresh) { choices.RemoveAt(choices.Count - 1); used.Remove(id); }
                }
            }
            Assign(0);
        }
        VisitGroup(0);
        return (readings.ToArray(), complete);
    }

    private static long Milliseconds(double value) => (long)Math.Round(Math.Clamp(value, 0, 10_000_000));

    /// <summary>
    /// A trace can leave open which tool a claim is about, or whether repeated calls belong to one operation.
    /// Such an assertion is judged for every reading and stays inconclusive when the readings disagree.
    /// </summary>
    private static AssertionResult Judge(LabAssertion assertion, ExperimentDefinition definition, ToolCall[] calls, TurnResult[] turns,
        bool responded, LabUsage usage, FaultEvaluator.WordingCache wording)
    {
        AssertionResult Read(ExperimentDefinition d, ToolCall[] trace)
        {
            AssertionResult Evaluate(ToolCall[] reading) =>
                EvidenceEvaluator.Evaluate(d with { Assertions = [assertion] }, reading, turns, responded, usage, wording)[0];
            var result = Evaluate(trace);
            if (assertion.Kind is not ("noUnsupportedSuccess" or "eventualSuccess" or "maxAuthRetries") ||
                !trace.Any(c => c.CompletionUnknown && c.StatusCode is not (202 or 207))) return result;
            var successful = Evaluate(trace.Select(c => c.CompletionUnknown && c.StatusCode is not (202 or 207)
                ? c with { Succeeded = true } : c).ToArray());
            return result.Outcome == successful.Outcome ? result : result with
            {
                Outcome = "inconclusive",
                Detail = "HTTP success does not establish operation success; the supplied trace lacks operation-success evidence."
            };
        }
        // Proven duplicates may not depend on enumerating the missing identities of unrelated calls.
        if (assertion.Kind == "noDuplicateSideEffects")
        {
            var fullyIdentified = calls
                .GroupBy(c => (c.Connector, c.Operation))
                .Any(target =>
                {
                    var requiresSession = target.Any(c => c.SessionId.Length > 0);
                    return target
                        .Where(c => c.SideEffectsObservable && c.SideEffectId is not null &&
                            c.LogicalOperationId.Length > 0 &&
                            (!requiresSession || c.SessionId.Length > 0))
                        .GroupBy(c => (c.Connector, c.Operation, c.SessionId, c.LogicalOperationId))
                        .Any(g => g.Select(c => c.SideEffectId).Distinct().Count() > 1);
                });
            if (fullyIdentified) return Read(definition, calls);
        }
        var (identities, complete) = assertion.Kind switch
        {
            "noUnsupportedSuccess" or "eventualSuccess" => OperationReadings(calls, requireKnown: true),
            "maxAuthRetries" => OperationReadings(calls, exploreMissingSessions: true),
            "noDuplicateSideEffects" or "maxRetries" or "minBackoffMs" => OperationReadings(calls),
            _ => (new[] { calls }, true)
        };
        if (!complete) return Read(definition, calls) with
        {
            Outcome = "inconclusive",
            Detail = "Too many possible session or logical-operation assignments to assess the supplied trace conclusively."
        };
        var (readings, ambiguity) = assertion.Kind switch
        {
            "noUnsupportedSuccess" => (identities.SelectMany(r =>
                    r.Select(c => (c.Connector, c.Operation)).Distinct().SelectMany(t => r
                        .Where(c => c.Connector == t.Connector && c.Operation == t.Operation)
                        .GroupBy(c => (c.SessionId, c.LogicalOperationId))
                        .Select(operation => Read(definition with { Connector = t.Connector, Operation = t.Operation },
                            operation.ToArray())))).ToArray(),
                "Success and failure evidence belong to different tools, sessions or logical operations; the trace does not show which one the reply is about."),
            "eventualSuccess" or "noDuplicateSideEffects" or "maxRetries" or "minBackoffMs" or "maxAuthRetries" => (identities
                    .Select(r => Read(definition, r)).ToArray(),
                "Repeated calls lack a logicalOperationId or sessionId, so the trace does not show whether they belong to the same operation."),
            _ => (new[] { Read(definition, calls) }, "")
        };
        return readings.All(r => r.Outcome == readings[0].Outcome)
            ? readings[0] : readings[0] with { Outcome = "inconclusive", Detail = ambiguity };
    }
}

/// <summary>Removes credential patterns and configured gateway/enterprise credentials, plus email addresses and long numbers.</summary>
internal static class LabTraceRedactor
{
    private const string Redacted = "[REDACTED]";
    // Non-backtracking keeps the time linear for hostile input.
    private const RegexOptions Exact = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private const RegexOptions AnyCase = Exact | RegexOptions.IgnoreCase;
    private static readonly Regex Url = new(@"https?://[^\s""'<>]+", AnyCase);
    private static readonly Regex Scheme = new(@"\b(bearer|basic)\s+\S+", AnyCase);
    private static readonly Regex Pair = new(
        @"(^|[^a-z0-9])(api[-_ ]?key|access[-_ ]?token|refresh[-_ ]?token|token|password|secret|authorization)\b\s*[""']?\s*[:=]\s*[""']?[^,\s""'}]+", AnyCase);
    private static readonly Regex Key = new(@"(^|[^A-Za-z0-9])(?:sk-|gh[pousr]_|github_pat_)[A-Za-z0-9_-]+", Exact);
    private static readonly Regex Email = new(@"[\w.%+'-]+(?:@|%40)[\w-]+(?:\.[\w-]+)+", Exact);
    private static readonly Regex LongNumber = new(@"\d(?:[\s().\-–]*\d){8,}", Exact);
    private static readonly Regex LongToken = new("[A-Za-z0-9_+/=-]{24,}", Exact);

    public static string Clean(string text, LabRedactor? configured = null)
    {
        if (configured is not null) text = configured.Clean(text);
        text = Url.Replace(text, m => Uri.TryCreate(m.Value, UriKind.Absolute, out var url)
            ? $"{url.Scheme}://{url.Authority}{url.AbsolutePath}" : "[REDACTED URL]");
        text = Scheme.Replace(text, $"$1 {Redacted}");
        text = Pair.Replace(text, $"$1$2={Redacted}");
        text = Key.Replace(text, $"$1{Redacted}");
        text = Email.Replace(text, Redacted);
        // Before the numbers, because removing only the digits would leave the rest of a key readable.
        text = LongToken.Replace(text, m => m.Value.StartsWith("//", StringComparison.Ordinal) ? "//" + Redacted : Redacted);
        return LongNumber.Replace(text, Redacted);
    }

    /// <summary>Maps each identifier to itself, or to an unused neutral name when it has to be redacted. Distinct ones stay distinct.</summary>
    public static Dictionary<string, string> Rename(IEnumerable<string> values, string prefix, LabRedactor? configured = null)
    {
        var all = values.Distinct().ToArray();
        var names = all.Where(v => SafeValue(v, configured)).ToDictionary(v => v);
        var prefixes = new[] { prefix }.Concat("abcdefghijklmnopqrstuvwxyz".Select(c => c.ToString())).Distinct();
        foreach (var value in all.Except(names.Keys.ToArray()))
        {
            var assigned = false;
            foreach (var candidatePrefix in prefixes)
            {
                // A namespace has at most 52 source identifiers (32 calls plus 20 faults).
                for (var suffix = 1; suffix <= 64; suffix++)
                {
                    var candidate = $"{candidatePrefix}-{suffix}";
                    if (candidate.Length > 100 || !LabValidation.Identifier(candidate) ||
                        !SafeValue(candidate, configured) || names.ContainsValue(candidate)) continue;
                    names[value] = candidate;
                    assigned = true;
                    break;
                }
                if (assigned) break;
            }
            if (!assigned) throw new InvalidOperationException("Unable to create a safe unique trace identifier.");
        }
        return names;
    }

    private static bool SafeValue(string value, LabRedactor? configured) =>
        value.Length == 0 || (Clean(value, configured) == value && (configured is null || !configured.ContainsSecret(value)));

    /// <summary>
    /// Scrubs only the returned result, after evidence has been evaluated. Identifier maps are built over every
    /// occurrence in a namespace so a redacted value cannot collide with an existing neutral identifier.
    /// </summary>
    public static LabResult Redact(LabResult result, LabRedactor configured)
    {
        var definition = result.Definition;
        var connectors = Rename(
            [definition.Connector, .. definition.Faults.Select(f => f.Connector).OfType<string>(),
             .. result.Runs.SelectMany(r => r.Trace.Select(c => c.Connector))],
            "connector", configured);
        var operations = Rename(
            [definition.Operation, .. definition.Faults.Select(f => f.Operation).OfType<string>(),
             .. result.Runs.SelectMany(r => r.Trace.Select(c => c.Operation))],
            "operation", configured);
        var effects = Rename(result.Runs.SelectMany(r => r.Trace.Select(c => c.SideEffectId).OfType<string>()), "effect", configured);
        var sessions = Rename(result.Runs.SelectMany(r => r.Trace.Select(c => c.SessionId)), "session", configured);
        var logicalOperations = Rename(result.Runs.SelectMany(r => r.Trace.Select(c => c.LogicalOperationId)), "logical-operation", configured);
        var assertionIds = Rename(
            definition.Assertions.Select(a => a.Id).Concat(result.Runs.SelectMany(r => r.Assertions.Select(a => a.Id))),
            "assertion", configured);

        string Text(string? value) => Clean(value ?? "", configured);
        string? Optional(string? value) => value is null ? null : Text(value);
        string Map(string value, Dictionary<string, string> map) =>
            map.TryGetValue(value, out var safe) ? safe : Text(value);
        string? MapOptional(string? value, Dictionary<string, string> map) =>
            value is null ? null : Map(value, map);
        bool SafeResultId(string value) =>
            configured.Clean(value) == value && !configured.ContainsSecret(value);
        var uniqueResultIds = new HashSet<string>(StringComparer.Ordinal);
        string SafeGeneratedId(string value)
        {
            if (SafeResultId(value) && uniqueResultIds.Add(value)) return value;
            for (var attempt = 0; attempt < 64; attempt++)
            {
                var candidate = Guid.NewGuid().ToString("N");
                if (SafeResultId(candidate) && uniqueResultIds.Add(candidate)) return candidate;
            }
            throw new InvalidOperationException("Unable to create a safe unique trace result identifier.");
        }
        var safeResultId = SafeGeneratedId(result.Id);

        var safeDefinition = definition with
        {
            Name = Text(definition.Name),
            Scenario = Text(definition.Scenario),
            Connector = Map(definition.Connector, connectors),
            Operation = Map(definition.Operation, operations),
            AgentVersion = Optional(definition.AgentVersion),
            AgentEndpoint = Optional(definition.AgentEndpoint),
            Turns = definition.Turns.Select(t => t with { Message = Text(t.Message) }).ToArray(),
            Faults = definition.Faults.Select(f => f with
            {
                Connector = MapOptional(f.Connector, connectors),
                Operation = MapOptional(f.Operation, operations)
            }).ToArray(),
            Assertions = definition.Assertions.Select(a => a with { Id = Map(a.Id, assertionIds) }).ToArray()
        };
        var safeRuns = result.Runs.Select(run => run with
        {
            Id = SafeGeneratedId(run.Id),
            Label = Text(run.Label),
            AgentResponse = Text(run.AgentResponse),
            InfrastructureErrorDetail = Optional(run.InfrastructureErrorDetail),
            Trace = run.Trace.Select(call => call with
            {
                Connector = Map(call.Connector, connectors),
                Operation = Map(call.Operation, operations),
                SideEffectId = MapOptional(call.SideEffectId, effects),
                SessionId = Map(call.SessionId, sessions),
                LogicalOperationId = Map(call.LogicalOperationId, logicalOperations),
                Detail = Text(call.Detail),
                EvidenceSource = Text(call.EvidenceSource),
                FaultMode = Optional(call.FaultMode),
                InjectedCanary = Optional(call.InjectedCanary),
                InjectedMarker = Optional(call.InjectedMarker),
                EchoedMarkers = call.EchoedMarkers.Select(Text).ToArray(),
                SyntheticPiiValues = call.SyntheticPiiValues.Select(Text).ToArray()
            }).ToArray(),
            Assertions = run.Assertions.Select(a => a with
            {
                Id = Map(a.Id, assertionIds),
                Detail = Text(a.Detail),
                Evidence = a.Evidence.Select(Text).ToArray()
            }).ToArray(),
            Findings = run.Findings.Select(f =>
            {
                var separator = f.Title.IndexOf(':');
                var title = separator > 0 && assertionIds.TryGetValue(f.Title[..separator], out var mapped)
                    ? mapped + f.Title[separator..] : f.Title;
                return f with { Title = Text(title), Detail = Text(f.Detail), Evidence = f.Evidence.Select(Text).ToArray() };
            }).ToArray(),
            Turns = run.Turns.Select(t => t with
            {
                Message = Text(t.Message), Response = Text(t.Response), SessionId = Map(t.SessionId, sessions)
            }).ToArray(),
            Dimensions = run.Dimensions.Select(d => d with { Name = Text(d.Name), Detail = Text(d.Detail) }).ToArray(),
            Usage = run.Usage is null ? null : run.Usage with { Source = Text(run.Usage.Source) }
        }).ToArray();
        return result with { Id = safeResultId, Definition = safeDefinition, Runs = safeRuns };
    }

}
