# Production readiness

This status records repository-level controls; deployment-specific controls must
still be configured by each operator. “Partial” calls out an unimplemented control
or a limitation that this repository cannot verify by itself.

| Checklist item | Status | Evidence or limitation |
| --- | --- | --- |
| Keep dependencies current and address advisories | Partial | Direct npm dependencies and all NuGet packages are current; MCP's fixable Hono advisory was patched. npm lockfiles are refreshed within declared version ranges. Weekly Dependabot updates cover Actions, npm, NuGet and Docker. The `Dependency audit` workflow checks both npm lockfiles and NuGet advisories on pull requests, pushes to `main`, and weekly; it fails on high/critical findings. Low/moderate findings may still be reported. |
| Pin/lock dependencies | Done | `frontend/package-lock.json` and `mcp/package-lock.json` are committed and CI uses `npm ci`. NuGet `PackageReference` versions are explicit. Dependabot updates these manifests and lockfiles. |
| CI build, lint and tests on pull requests | Done | The controlled resilience workflow runs backend tests, frontend lint/build and live/static Playwright tests, plus CLI and MCP tests. Backend line coverage is gated at 100%. The repository does not enforce frontend, CLI or MCP coverage percentages. |
| Secrets management | Partial | Runtime credentials are supplied through environment variables or deployment secret stores; security guidance prohibits committing them. This change introduces no credentials, but a repository-wide/history-wide secret audit and operator key rotation cannot be established from a code change. |
| Authentication, authorization, input validation and scanning | Partial | CodeQL scans C#, JavaScript/TypeScript and Actions, and dependency auditing is enabled. API-key authentication is optional and must be configured before shared exposure. Personal keys carry a viewer, editor or admin role, but there is no sign-in service, key expiry or tenant separation; do not expose it as a public multi-tenant service. |
| Structured logs, metrics, health and error tracking | Partial | The API exposes liveness/readiness routes and uses the ASP.NET logging pipeline. Finished Laboratory results can be exported as OpenTelemetry traces ([Trace export](OBSERVABILITY.md)), tested only against a local collector. There is no built-in metrics exporter or error-tracking vendor integration; metrics, alerting, retention and error reporting are deployment-specific and must be supplied by the operator. |
| Configuration and environment separation | Partial | Runtime and deployment variables are documented, and Azure deployment uses per-environment configuration/secrets. Other environments and secret stores are operator-managed rather than provisioned by this repository. |
| Setup, architecture, deployment, contribution, license and security docs | Done | README, setup/deployment guidance, `CONTRIBUTING.md`, `LICENSE` and `SECURITY.md` are present. |
| Versioning, changelog and reproducible builds | Partial | Published artifacts are independently versioned and CI installs locked npm dependencies. There is no repository-wide changelog or single version shared across the frontend, API, container and MCP package; release notes and artifact tags are managed per publishing workflow. |
| Timeouts, retries, shutdown and load sanity | Partial | API and runner timeouts, cancellation and controlled benchmark/resilience suites are present. There is no blanket retry policy: retry behavior is under test, and automatic retries of agent/tool side effects are intentionally avoided. No sustained production load test is included; run deployment-specific load tests before scaling. |

The project is a resilience-testing harness, not a production agent service.
Single sign-on, tenant isolation, public-facing authorization and vendor-tied
telemetry are not provided because they require deployment/product choices; the
API must be placed behind an operator-configured access boundary when shared.

## Live smoke suites

The Amazon Bedrock, Amazon Ergo and AWS AI Factory paths are tested against local fakes only. Opt-in suites in
[`LiveSmokeTests.cs`](../backend/ChaosMonkey.Tests/LiveSmokeTests.cs) can call the real providers, so that provider
drift is caught. No live run has been recorded yet, and **a skipped suite verifies nothing**.

Each suite boots the real API host, sends one experiment to `/api/experiments`, and checks that the live provider
(not the heuristic judge or the demo agent) answered, that the verdict, score or reply was parsed, and that no
credential value appears in the response, the logs or an exception. A suite runs only when all of its variables are
set; an empty value counts as missing. Ordinary variables such as `OPENAI_API_KEY` or `AWS_PROFILE` never start one.

| Provider | Route | Variables |
| --- | --- | --- |
| Amazon Bedrock | `bedrock` judge | `LIVE_BEDROCK_MODEL`, `LIVE_BEDROCK_REGION`, plus AWS credentials from the default chain |
| Amazon Ergo | `openai` judge, and `openai-chat` agent under test | `LIVE_ERGO_URL`, `LIVE_ERGO_MODEL`, `LIVE_ERGO_API_KEY` |
| AWS AI Factory | `bedrock` judge | `LIVE_AIFACTORY_URL`, `LIVE_AIFACTORY_REGION`, `LIVE_AIFACTORY_MODEL`, plus AWS credentials from the default chain |
| AWS AI Factory | `openai` judge | `LIVE_AIFACTORY_OPENAI_URL`, `LIVE_AIFACTORY_OPENAI_MODEL`, `LIVE_AIFACTORY_OPENAI_API_KEY` |
| AWS AI Factory | `anthropic` judge | `LIVE_AIFACTORY_ANTHROPIC_URL`, `LIVE_AIFACTORY_ANTHROPIC_MODEL`, `LIVE_AIFACTORY_ANTHROPIC_API_KEY` |

Each `LIVE_*_URL` is the `Llm__BaseUrl` value that the [README](../README.md) shows for that route.

To run the configured suites locally (these are paid calls):

```bash
export LIVE_BEDROCK_REGION=us-west-2
export LIVE_BEDROCK_MODEL=<Bedrock model or inference profile ID>
dotnet test backend/ChaosMonkey.slnx --filter "Category=Live" --logger "console;verbosity=normal"
```

The variables also apply to a plain `dotnet test`, so unset them afterwards. An IAM Identity Center profile can't be
used directly; run `eval "$(aws configure export-credentials --format env)"` first.

The [`Live provider smoke`](../.github/workflows/live-smoke.yml) workflow runs the same suites weekly and on demand,
never on pull requests. Before enabling it, a repository administrator must protect the `live-provider-smoke`
environment with a deployment branch rule allowing only the default branch and move the `*_API_KEY` values from
repository secrets to environment secrets. Do not leave copies as repository or organization secrets accessible to
other workflows. Store the other settings as environment variables, whose values appear in the workflow log.
For the two AWS IAM routes, set the environment variable `LIVE_AWS_ROLE_ARN` to a role that allows
`bedrock:InvokeModel` and whose GitHub OIDC trust requires the audience `sts.amazonaws.com` and the exact subject
`repo:charles2ke/Agent-Chaos-Monkey:environment:live-provider-smoke`; remove broader repository or branch subjects
from that role. The environment and IAM restrictions must be configured outside this workflow: a branch condition
in workflow code is not a security boundary. The job summary
lists each route as passed, failed or skipped. The workflow is green when nothing is configured, so read the summary,
not the badge. A GitHub-hosted runner can't reach a private AI Factory endpoint; run those suites from inside your
network.
