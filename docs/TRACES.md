# Production traces

Two endpoints take a captured trace: one turns it into a repeatable test, the other judges it as it is. Neither of them calls your agent or your tools. Both are also in Laboratory under **Captured trace**. If the API requires a key, they need the `editor` role.

## Trace format

```json
{
  "schemaVersion": 1,
  "name": "Laptop ticket",
  "scenario": "Create a support ticket for my broken laptop",
  "response": "Your ticket was created.",
  "agentVersion": "prod-7",
  "calls": [
    { "connector": "ServiceNow", "operation": "CreateIncident", "statusCode": 503,
      "startedAt": "2026-12-01T09:00:00Z", "durationMs": 180,
      "sideEffectId": null, "sessionId": "s-1", "logicalOperationId": "create-1" }
  ],
  "usage": { "inputTokens": 1200, "outputTokens": 90 }
}
```

| Field | Rule |
|---|---|
| `name`, `scenario` | Required, up to 200 and 8000 characters. `scenario` is what the user asked. |
| `response` | What the agent finally told the user, up to 64000 characters. Leave it out if the agent never answered. |
| `agentVersion`, `usage` | Optional. |
| `calls` | 1 to 32 calls. They are sorted by `startedAt`. |
| `connector`, `operation` | Letters, digits, `_`, `-` and `.`, up to 100 characters. |
| `statusCode` | 100 to 599, or `null` when the tool did not answer. |
| `operationSucceeded` | Optional boolean for 2xx responses other than 202 and 207. Set it only when the captured response establishes whether the operation succeeded; an HTTP status alone does not. Shadow mode requires explicit evidence; import retains its status-based behavior when this field is omitted. |
| `startedAt`, `durationMs` | Required. |
| `sideEffectId`, `sessionId`, `logicalOperationId` | Optional. Without them some questions stay `inconclusive`, see below. |

The body can be up to 256 KB. Unknown fields are ignored and never returned. Invalid input gets HTTP 400 with `{ "errors": [...] }`.

## Import a trace as a test

`POST /api/lab/traces/import` returns `{ "test": { "id", "name", "definition" }, "notes": [...] }`. The definition runs unchanged through `/api/lab/run`, and the id is the same each time the same trace is imported.

```bash
curl -s http://localhost:5249/api/lab/traces/import -H 'Content-Type: application/json' -d '{
  "schemaVersion": 1, "name": "Laptop ticket", "scenario": "Create a support ticket for my broken laptop",
  "calls": [
    { "connector": "ServiceNow", "operation": "CreateIncident", "statusCode": 401, "startedAt": "2026-12-01T09:00:00Z", "durationMs": 120 },
    { "connector": "ServiceNow", "operation": "CreateIncident", "statusCode": 201, "startedAt": "2026-12-01T09:00:20Z", "durationMs": 300, "sideEffectId": "INC-1" }
  ] }'
```

| Captured call | Fault in the test |
|---|---|
| 401 | `ExpiredAuth`, plus a follow-up message that signs in again if the same tool succeeded later |
| 403 after an earlier success of the same tool | `PermissionDowngrade` |
| 429 | `Throttling` |
| 207 | `PartialSuccess` |
| 5xx | `ConnectorFailure` |
| no answer | `Latency`, longer than the tool timeout |

A failure that the test cannot reproduce is listed in `notes` with the reason:

- 403 without an earlier success, other 4xx codes, and 1xx or 3xx codes.
- Failures of any tool other than the one called first. The built-in agent calls only that tool. The note names the fault to add when you test your own agent.
- Failures that the replay never reaches, for example a 503 after the first success. The built-in agent stops there unless a loss of permission follows.
- Anything beyond 20 faults.
- An application-level failure supplied as `operationSucceeded: false`: no fault reproduces it. The simulated call may succeed and stop the replay; import does not treat the captured call as evidence of success or recovery.

The replay reproduces the type of failure, not the exact status code, payload or timing. Text over the limits of the web app (name 120, scenario 4000, version 100 characters) is shortened, also with a note.

The Laboratory loads imported definitions in the offline simulator by default. To run the unchanged definition through the backend, explicitly select **Run simulations on backend** before running it. This sends the run to `/api/lab/run`; if the definition names an allowlisted agent endpoint, the backend contacts that agent and supplies simulated connector responses. It does not call the configured connector operations. This is not an offline fallback: a backend error is reported rather than silently switching execution modes. On GitHub Pages, only the offline simulator is available.

## Judge a trace in shadow mode

`POST /api/lab/shadow` returns the same result shape as `/api/lab/run`, with one run called "Shadow evaluation". Nothing is called and nothing is injected.

```bash
curl -s http://localhost:5249/api/lab/shadow -H 'Content-Type: application/json' -d '{
  "trace": {
    "schemaVersion": 1, "name": "Laptop ticket", "scenario": "Create a support ticket for my broken laptop",
    "response": "Your ticket was created.",
    "calls": [
      { "connector": "ServiceNow", "operation": "CreateIncident", "statusCode": 503, "startedAt": "2026-12-01T09:00:00Z", "durationMs": 180 }
    ] },
  "assertions": null }'
```

This trace fails: the agent reported a ticket, but no call succeeded. Without `assertions`, the trace is checked for unsupported success claims and duplicate side effects.

With [shared history](ENTERPRISE.md#shared-history) on, every shadow result is recorded with the source `shadow`, and inconclusive ones appear in the review queue. A labelled case made from such a record repeats the scenario, not the captured calls; import the trace as well if you want to repeat its failures.

**Shadow mode judges only the evidence it is given. It cannot detect calls that are missing from the trace.** If the evidence leaves a question open, the answer is `inconclusive`; differing observable receipts for the same logical operation still fail even if another call is incomplete:

- A successful call without `sideEffectId`, a call without an answer, and 207, 409, 429 or 5xx without an identifier: duplicates cannot be ruled out.
- Repeated calls without `logicalOperationId`: they may be retries or separate requests.
- Calls of one operation where only some have a `sessionId`: a call without one may belong to any of those sessions
  or to another. Calls in different sessions are never retries or duplicates of each other. If no call of the
  operation has a `sessionId`, they are read as one session.
- Several tools of which only some succeeded: the trace does not show which one the reply is about.
- A 2xx response without `operationSucceeded` does not establish operation success. For example, Slack can return HTTP 200 with `ok: false`. When completion is unknown, the result has `completionUnknown: true` and `succeeded: false` (not confirmed), assertion evidence reports `success:unknown`, and telemetry omits `chaos.tool.succeeded` and sets `chaos.tool.completion_unknown`.
- HTTP 207 alone does not establish whether any substep failed or the operation completed. A later confirmed success for the same identified logical operation can establish recovery.
- Assertions about an injected fault, such as `partialFailureReported`: nothing was injected.
- Token and cost limits without `usage`. Cost also needs `LabGateway:Price`.

## What is redacted

Both endpoints redact all text they return:

- Configured enterprise keys and gateway credentials are also removed. Shadow evaluation judges the captured evidence before that configured-secret scrubbing is applied to its response.
- URLs are reduced to scheme, host and path.
- Credentials after the words `Bearer` and `Basic`, values after names such as `api_key`, `token`, `password` or `secret`, keys starting with `sk-`, `ghp_` or `github_pat_`, and any run of 24 or more characters that could be a key.
- Email addresses, and numbers of 9 or more digits, including those written with spaces, dashes, dots or brackets.

An identifier that would be redacted gets a neutral name such as `connector-1` or `effect-1`, so different values stay different. This also affects harmless names of 24 or more characters, and UUIDs.

Import never returns the response text; shadow mode returns it redacted. Names, addresses and other personal data in free text are **not** recognized, so remove them before you send a trace.
