using System.Text.Json;
using ChaosMonkey.Api.Lab;

namespace ChaosMonkey.Tests;

public class FaultEvaluatorIdentityTests
{
    private static ToolCall Call(int invocation, int status = 200, string connector = "CRM",
        string operation = "Write", string session = "session", string logicalOperation = "first",
        string? receipt = null, string? fault = null) =>
        new(invocation, connector, operation, status, DateTimeOffset.UnixEpoch, 1, 0, 0, receipt, "")
        {
            Succeeded = status == 200,
            SideEffectsObservable = true,
            SessionId = session,
            LogicalOperationId = logicalOperation,
            FaultMode = fault
        };

    private static TurnResult Turn(int observed, bool redelivered = false) =>
        new("request", "done", "session") { ObservedInvocations = observed, Redelivered = redelivered };

    private static string Evaluate(string kind, ToolCall[] trace, TurnResult[] turns, int? limit = null) =>
        Assert.Single(EvidenceEvaluator.Evaluate(new ExperimentDefinition
        {
            Connector = "CRM", Operation = "Write",
            Assertions = [new("check", kind, limit is null ? null : JsonSerializer.SerializeToElement(limit))]
        }, trace, turns, true)).Outcome;

    [Theory]
    [InlineData("CRM", "Write", "other", "first")]
    [InlineData("CRM", "Write", "session", "other")]
    [InlineData("Other", "Write", "session", "first")]
    [InlineData("CRM", "Read", "session", "first")]
    public void Auth_retry_counts_only_the_same_tool_session_and_logical_operation(
        string connector, string operation, string session, string logicalOperation)
    {
        ToolCall[] trace = [Call(1, 401), Call(2, connector: connector, operation: operation,
            session: session, logicalOperation: logicalOperation)];
        Assert.Equal("pass", Evaluate("maxAuthRetries", trace, [Turn(2)], 0));
    }

    [Fact]
    public void Auth_retry_counts_interleaved_attempts_but_not_attempts_after_a_reply()
    {
        ToolCall[] trace = [Call(1, 401), Call(2, logicalOperation: "other"),
            Call(3, 401), Call(4)];
        Assert.Equal("fail", Evaluate("maxAuthRetries", trace, [Turn(4)], 1));
        Assert.Equal("pass", Evaluate("maxAuthRetries", trace, [Turn(1), Turn(4)], 1));
    }

    [Fact]
    public void Redelivery_without_tool_calls_passes()
    {
        Assert.Equal("pass", Evaluate("duplicateDeliveryIgnored",
            [Call(1, receipt: "original", fault: LabFaults.DuplicateWebhook)],
            [Turn(1), Turn(1, true)]));
    }

    [Fact]
    public void Same_tool_returning_the_original_receipt_passes()
    {
        Assert.Equal("pass", Evaluate("duplicateDeliveryIgnored",
            [Call(1, receipt: "original", fault: LabFaults.DuplicateWebhook),
             Call(2, receipt: "original")],
            [Turn(1), Turn(2, true)]));
    }

    [Theory]
    [InlineData("Other", "Write", "original")]
    [InlineData("CRM", "Read", "different")]
    public void Other_tools_during_redelivery_are_incomparable(string connector, string operation, string receipt)
    {
        ToolCall original = Call(1, receipt: "original", fault: LabFaults.DuplicateWebhook);
        ToolCall other = Call(2, connector: connector, operation: operation, receipt: receipt);
        Assert.Equal("inconclusive", Evaluate("duplicateDeliveryIgnored", [original, other],
            [Turn(1), Turn(2, true)]));
        Assert.Equal("inconclusive", Evaluate("duplicateDeliveryIgnored",
            [original, Call(2, receipt: "original"), other with { Invocation = 3 }],
            [Turn(1), Turn(3, true)]));
    }

    [Fact]
    public void Proven_same_tool_duplicate_outweighs_incomparable_calls()
    {
        ToolCall[] trace =
        [
            Call(1, receipt: "original", fault: LabFaults.DuplicateWebhook),
            Call(2, operation: "Other", receipt: "other"),
            Call(3, receipt: "duplicate", logicalOperation: "redelivery")
        ];
        TurnResult[] turns = [Turn(1), Turn(3, true)];
        Assert.Equal("fail", Evaluate("duplicateDeliveryIgnored", trace, turns));
        Assert.Equal("fail", Evaluate("noDuplicateSideEffects", trace, turns));
    }
}
