# Running Agent Chaos Monkey inside an enterprise

Agent Chaos Monkey is a test harness for agent resilience, not a production service
for end users. This guide covers what an internal platform team needs in order to
host it for their own engineers: access control, request budgets, probes,
traceability, and the boundaries the harness deliberately keeps.

## Threat model in one paragraph

The API deliberately injects failures into calls made **to agents you own**. It never
accepts an arbitrary upstream URL from a caller: agent endpoints and connector
operations are exact-match allowlisted in configuration, the tool gateway is off by
default, and capability tokens are bound to a single run. Those invariants are listed
in [`CONTRIBUTING.md`](../CONTRIBUTING.md#security-boundary-rules-do-not-weaken) and must
not be relaxed by a deployment. The controls on this page sit *in front* of that
boundary; they do not replace it.

## Access control

The API ships with no authentication because the default experience is a local demo.
For any shared or hosted deployment, require a shared key:

```bash
# Preferred: an ambient variable, so the secret never lands in a config file or image.
export CHAOS_MONKEY_API_KEY='<generated-secret>'

# Equivalent, if your platform injects configuration instead of environment variables:
export Enterprise__ApiKey='<generated-secret>'
```

When a key is configured, every request must present it in the `X-Api-Key` header.
Two routes stay open by design:

| Route | Why it is exempt |
| --- | --- |
| `/api/health`, `/api/health/ready` | Orchestrator probes must work without a secret. |
| `/api/lab/gateway/{runId}` | The agent under test authenticates with its ephemeral, run-scoped capability token, not with your operator key. |

Keys are compared in fixed time. Rotate by updating the secret and restarting the
revision.

### Personal keys and roles

Give each person or pipeline its own key, so that the shared history shows who ran what:

```bash
export Enterprise__Users__0__Name='ada'
export Enterprise__Users__0__ApiKey='<generated-secret>'
export Enterprise__Users__0__Role='editor'
```

| Role | Allowed |
| --- | --- |
| `viewer` (default) | Read everything, including the shared history |
| `editor` | Also run experiments, import records and traces, set baselines and review inconclusive runs |
| `admin` | Also delete history records |

The shared key still works and acts as an admin called `shared-key`. Names can contain letters, digits, `.`, `_`,
`-` and `@`. Every key must be different and have at least 16 characters without spaces.

- **Browser:** enter the key in Laboratory under **Team access key**. It is sent with every request of the page and
  stays in memory only, so you enter it again after a reload.
- **CLI and MCP server:** set `CHAOS_API_KEY`.
- **Other clients:** send the `X-Api-Key` header.

> These keys are a deployment control, not single sign-on: they have no expiry and no self-service. Put the API behind
> your existing ingress (App Gateway, Front Door, an API gateway, or a service mesh) when you need OAuth/Entra ID
> sign-in, SSO or IP allowlisting.

## Shared history

By default, Laboratory history stays in each browser. To share it, give the API a folder:

```bash
export LabHistory__Path=/data/chaos-history
```

The server then records every Laboratory run, suite test and shadow result with the caller's name. A record holds the
definition, outcome and score, redacted by the same rules as a browser export; it never holds tool payloads.

| Setting | Default | Meaning |
| --- | --- | --- |
| `LabHistory__Path` | off | Folder for the records. The API does not start if no key is configured or if it can't write there. |
| `LabHistory__MaxRecords` | `1000` | The oldest records above this number are deleted, except baselines, reviewed records and the newest unprotected record. These exceptions can exceed the limit. |
| `LabHistory__ReviewExcerpts` | `true` | For inconclusive runs, also keep up to 2000 characters of the agent's redacted reply, so that a reviewer can judge it. Set `false` to keep no replies. |

- The container runs as UID 1654, so a mounted volume must be writable for that user.
- Several replicas can share the folder. The AWS template can create it (`ENABLE_SHARED_HISTORY=true`); the `azd`
  template does not, so mount your own volume there.
- Each definition has one baseline for the whole team; the last person to set it wins.
- Records can be exported from Laboratory and imported into another server or a browser.

| Route | Role | Purpose |
| --- | --- | --- |
| `GET /api/lab/history?limit=100` | viewer | Newest records with author, baseline and review decisions (up to 1000) |
| `GET /api/lab/history/labelled-cases` | viewer | Reviewed runs as a suite, to be run as regression tests (up to 100; `limit` and `offset` read it in parts) |
| `POST /api/lab/history/import` | editor | Add exported records |
| `PUT /api/lab/history/{key}/baseline` | editor | Make a record the baseline of its definition |
| `POST /api/lab/history/{key}/annotations` | editor | Judge an inconclusive run as `pass`, `fail` or `unclear`, with a note |
| `DELETE /api/lab/history/{key}` | admin | Delete a record for everyone |

A decision is stored next to the record; the recorded outcome never changes. A run whose latest decision is `unclear`
stays in the review queue.
When a run or shadow result can't be saved, for example because the volume is full, the response still carries the
result and adds `"sharedHistoryRecorded": false`, and Laboratory shows a warning.
Labelled cases use a stable experiment ID, so a later review of the same experiment updates its case when imported again.
Cases imported with the older record-based IDs need to be removed from a local suite once to avoid duplicates.
For older records, pass the response's `nextCursor` as the `cursor` query parameter until it is null.
The cursor remains usable if records already returned are deleted; pagination is not a snapshot of concurrent writes.

## Request budgets

A fixed-window budget is applied per calling IP address in each API process:

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enterprise__RateLimitPermitsPerWindow` | `600` | Requests allowed per window. `0` disables limiting. |
| `Enterprise__RateLimitWindowSeconds` | `60` | Window length in seconds. |

Rejected callers receive `429 Too Many Requests` with a `Retry-After` header. Probes
and authenticated gateway callbacks are exempt — gateway callbacks come from the
agent under test and already carry their own per-run caps (90 seconds, 32 tool
calls), so throttling them would distort the experiment rather than protect the
host. Unauthenticated or invalid callback attempts remain in the per-caller
budget.

The built-in limiter is a per-instance backstop. On multi-replica deployments, or
when `RemoteIpAddress` is an ingress peer rather than the original client, enforce
organization-wide quotas at a trusted edge or proxy. If your ingress already
enforces quotas, set the permit count to `0` and let the edge own it.

## Probes

| Route | Purpose | Returns |
| --- | --- | --- |
| `GET /api/health` | Liveness | `{ "status": "ok" }` |
| `GET /api/health/ready` | Readiness | judge configuration, gateway state, whether a key is required, whether limiting and shared history are on |

The `azd` template wires both into the Container App (`infra/core/resources.bicep`), so
a revision only takes traffic once it reports the configuration it will serve with.
Readiness is also the fastest way to confirm a deployment is hardened:

```bash
curl -s https://<api-host>/api/health/ready
# {"status":"ready","evaluator":"heuristic-only","gatewayEnabled":false,
#  "apiKeyRequired":true,"rateLimited":true,"sharedHistory":false}
```

## Traceability

Every response carries a correlation identifier. Send your own value in
`X-Correlation-Id` (up to 128 characters) and it is echoed back; omit it and the host
returns its trace identifier. Include that value in bug reports and incident notes —
it links a user complaint to the request in your logs.

Set `Enterprise__CorrelationHeader` if your platform standardises on a different
safe header name. The API rejects invalid names and reserved headers such as
`X-Api-Key`, `Authorization`, cookies, rate-limit response headers, and the fixed
security headers.

## Response hardening

Every response also carries `X-Content-Type-Options: nosniff`,
`X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`,
`Cross-Origin-Resource-Policy: cross-origin`, and a `default-src 'none'` content
security policy. The API serves JSON only, and the cross-origin resource policy
allows the separate Static Web App origin to read API responses that pass CORS.

Browser access is restricted by CORS. Set `AllowedOrigins__0..n` to the exact origins
of your UI deployments — the wildcard is never used.

## Credentials for the judge

The LLM judge is optional; without it the harness falls back to a heuristic evaluator
and `/api/health/ready` reports `heuristic-only`. When you do configure it:

- Prefer a keyless provider: **Azure OpenAI with Entra ID** (`Llm__Provider=azure`) or
  **Amazon Bedrock with AWS IAM** (`Llm__Provider=bedrock`). The host refuses to use an API key
  for either, so a managed identity or an IAM role is the only credential in play, and
  `/api/evaluator` reports `authentication` as `entra-id` or `aws-iam`.
- For key-based providers, inject `Llm__ApiKey` (or `ANTHROPIC_API_KEY` / `OPENAI_API_KEY`)
  from your secret store. Never bake it into an image or a config file in source control.

### Data residency and sovereignty

When both the judge and the agents under test must stay in your own data center, an
[AWS AI Factory](https://aws.amazon.com/about-aws/global-infrastructure/ai-factories/) runs
Amazon Bedrock inference there. Point `Llm__BaseUrl` at the factory's Bedrock endpoint and
allowlist the factory-hosted agents by exact HTTPS URL; see
[Deploying to AWS or an AWS AI Factory](DEPLOY_AWS.md). To show where judging happened,
`GET /api/evaluator` reports the judge's `endpointHost`, and every run saves it as
`report.evaluatorEndpointHost` next to `report.evaluatorModel`. Only the host name is recorded,
never a URL, key or AWS credential. This has been tested against a fake Bedrock endpoint only,
not against an AI Factory.

## Supply chain and change management

- Images are published to `ghcr.io/charles2ke/agent-chaos-monkey-api`; pin a digest or a
  released `api-v*` tag rather than `latest`, and mirror it into your own registry if
  your policy requires it.
- `.github/dependabot.yml` keeps NuGet, npm, Docker and Actions dependencies current.
- CodeQL, a controlled resilience suite, and a **100% backend line coverage** gate run on
  every pull request.
- Supported versions and the private vulnerability reporting process are documented in
  [`SECURITY.md`](../SECURITY.md); support expectations are in [`SUPPORT.md`](../SUPPORT.md).

## Data handling

Runs are held in memory, and the API stores nothing unless you turn on
[shared history](#shared-history). Saved tests and local history live in the browser of
whoever uses the UI, and exported results are written by the CLI to whatever path you
choose. Credential-shaped fields are redacted from saved, shared and exported records, but
redaction can't recognize every secret or name, and the scenarios you write are your data:
do not put customer content or secrets into run definitions.

## Deployment checklist

- [ ] `CHAOS_MONKEY_API_KEY` (or `Enterprise__ApiKey`) and any personal keys set from a secret store
- [ ] If shared history is on: `LabHistory__Path` on backed-up storage, and `LabHistory__ReviewExcerpts` decided
- [ ] `AllowedOrigins__*` limited to your UI origins
- [ ] Request budget tuned, or organization-wide quotas delegated to your ingress
- [ ] Liveness and readiness probes wired into the platform
- [ ] `LabGateway__Enabled` left `false` unless you are driving a real agent, and every
      `AgentEndpoints`/`Agents`/`Operations` entry reviewed as an exact allowlist entry
- [ ] Judge credentials injected at runtime, Entra ID or AWS IAM preferred
- [ ] Container image pinned to a digest or released tag
- [ ] Correlation ids captured in your log pipeline
