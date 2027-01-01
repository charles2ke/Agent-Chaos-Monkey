# Trace export

The API can send every finished Laboratory result to an OpenTelemetry backend, next to the traces you already collect.
Export is off until you configure an OTLP endpoint.

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
```

Without `OTEL_EXPORTER_OTLP_PROTOCOL` the exporter uses gRPC, usually on port 4317. To export traces to a separate
address, set `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`; with `http/protobuf` it must be the full URL, including `/v1/traces`.
The other settings have no trace-specific version here, so use the general names.
Use `OTEL_EXPORTER_OTLP_HEADERS` for a backend that needs authentication, and `OTEL_SERVICE_NAME` to replace the default
service name `agent-chaos-monkey`.

## Spans

The activity source is `ChaosMonkey.Laboratory`. Each result is a separate trace:

| Span | One per | Main attributes |
| --- | --- | --- |
| `chaos.experiment` | Result | `chaos.experiment.name`, `chaos.connector`, `chaos.operation`, `chaos.simulation`, `chaos.outcome` |
| `chaos.run` | Run | `chaos.run.label`, `chaos.fault.modes`, `chaos.tool_calls`, `chaos.usage.*`, `chaos.outcome` |
| `execute_tool <connector>.<operation>` | Tool call | `chaos.tool.status_code`, `chaos.tool.invocation`, `chaos.fault.mode`, `chaos.injected_delay_ms` |
| `chaos.assertion` | Assertion | `chaos.assertion.id`, `chaos.assertion.kind`, `chaos.assertion.severity`, `chaos.outcome` |

- A span has status Error only when its outcome is `fail`. For `inconclusive`, look at `chaos.outcome`.
- Tool spans have no outcome; `chaos.tool.succeeded` tells whether the call worked.
- `http.response.status_code` is set only when a real connector answered and no fault changed the answer.
- Token counts and cost are present only when they are known.
- Tool spans carry measured times. A run's start is derived from the previous run's end, because the evidence does not
  record it. Assertion spans have no duration.

Spans never contain scenarios, messages, agent replies, response bodies, side-effect IDs, endpoint URLs, credentials or
injected markers. Configured gateway and agent credentials and all shared and per-user enterprise API keys are scrubbed
from span names and string attributes, including result, run and assertion identifiers. Other names you choose for
experiments, connectors, operations and assertions are still included, so keep confidential text out of those.
