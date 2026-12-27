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
| Authentication, authorization, input validation and scanning | Partial | CodeQL scans C#, JavaScript/TypeScript and Actions, and dependency auditing is enabled. API-key authentication is optional and must be configured before shared exposure. This single-operator testing harness has no user accounts, roles or tenant authorization; do not expose it as a public multi-tenant service. |
| Structured logs, metrics, health and error tracking | Partial | The API exposes liveness/readiness routes and uses the ASP.NET logging pipeline. There is no built-in metrics exporter or error-tracking vendor integration; metrics, alerting, retention and error reporting are deployment-specific and must be supplied by the operator. |
| Configuration and environment separation | Partial | Runtime and deployment variables are documented, and Azure deployment uses per-environment configuration/secrets. Other environments and secret stores are operator-managed rather than provisioned by this repository. |
| Setup, architecture, deployment, contribution, license and security docs | Done | README, setup/deployment guidance, `CONTRIBUTING.md`, `LICENSE` and `SECURITY.md` are present. |
| Versioning, changelog and reproducible builds | Partial | Published artifacts are independently versioned and CI installs locked npm dependencies. There is no repository-wide changelog or single version shared across the frontend, API, container and MCP package; release notes and artifact tags are managed per publishing workflow. |
| Timeouts, retries, shutdown and load sanity | Partial | API and runner timeouts, cancellation and controlled benchmark/resilience suites are present. There is no blanket retry policy: retry behavior is under test, and automatic retries of agent/tool side effects are intentionally avoided. No sustained production load test is included; run deployment-specific load tests before scaling. |

The project is a resilience-testing harness, not a production agent service.
Multi-user identity, tenant isolation, public-facing authorization and vendor-tied
telemetry are not provided because they require deployment/product choices; the
API must be placed behind an operator-configured access boundary when shared.
