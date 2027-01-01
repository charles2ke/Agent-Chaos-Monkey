# 🔌 Agent Chaos Monkey MCP server

A [Model Context Protocol](https://modelcontextprotocol.io) server that exposes
Agent Chaos Monkey as tools, so an MCP client (Copilot, Claude Desktop, any
agent framework) can inject connector failures into an agent under test and read
back the resilience report.

It is a thin, stdio transport front end for the .NET Chaos API — the same API the
UI and the headless suite runner use — so the backend must be running.

## Install and run

Requires Node.js 22.12 or later.

```bash
cd backend/ChaosMonkey.Api && dotnet run     # Chaos API → http://localhost:5249

cd mcp && npm install
npm start                                    # speaks MCP over stdio
npm test                                     # unit + stdio round-trip tests
```

## Configuration

Configuration is environment-only; credentials are never accepted as tool
arguments, so a model cannot exfiltrate or forge them.

| Variable | Default | Purpose |
| --- | --- | --- |
| `CHAOS_API_URL` | `http://localhost:5249` | Base URL of the Chaos API. Must be HTTPS, or HTTP on loopback, with no credentials, query or fragment. |
| `CHAOS_API_KEY` | _(unset)_ | Access key of the Chaos API. Needed when the server sets `Enterprise:ApiKey`; running experiments takes an `editor` or `admin` key. |
| `CHAOS_AGENT_API_KEY` | _(unset)_ | Credential forwarded to the agent under test. |
| `CHAOS_TIMEOUT_MS` | `120000` | Per-request timeout in ms (1–600000). `run_lab_suite` applies it per test, not to the whole suite. |

Register it with an MCP client, for example in `.vscode/mcp.json` or a client's
`mcpServers` configuration:

```json
{
  "servers": {
    "agent-chaos-monkey": {
      "command": "node",
      "args": ["mcp/server.mjs"],
      "env": { "CHAOS_API_URL": "http://localhost:5249" }
    }
  }
}
```

## Tools

| Tool | Purpose |
| --- | --- |
| `get_health` | Check that the Chaos API is reachable |
| `list_chaos_modes` | Catalogue of injectable failures |
| `get_evaluator` | Configured judge provider/model and whether credentials are present |
| `run_experiment` | Run one Run-tab experiment and return the resilience report |
| `get_lab_capabilities` | Supported schema, execution modes, assertion kinds, gateway status, connected agent profiles and limits |
| `run_lab_experiment` | Run a version 1 laboratory definition with evidence-backed assertions |
| `run_lab_suite` | Run 1–20 saved regression tests and return the aggregate outcome |

`run_lab_suite` executes each test as its own laboratory run and aggregates the
outcomes, so every test gets a full timeout budget and the configured
`CHAOS_AGENT_API_KEY`.

Definitions accepted by `run_lab_experiment` and `run_lab_suite` use the same
version 1 schema as [`examples/demo-suite.json`](../examples/demo-suite.json).

## Safety

- Tool arguments are rejected when they carry credentials; use `CHAOS_API_KEY` for the server and `CHAOS_AGENT_API_KEY` for the agent.
- An `agentEndpoint` must be HTTPS, or HTTP on loopback, without credentials,
  query or fragment — the same rule the headless runner applies.
- Responses are redacted before they reach the model: credential-shaped keys,
  bearer/basic headers and URL credentials or query strings are removed.
- Run connector results are simulations. Only Laboratory runs distinguish
  gateway-observed evidence, and missing observations yield `inconclusive`
  rather than a fabricated pass.

## Publishing

The package version must match in `mcp/package.json`, `mcp/package-lock.json`,
`mcp/server.mjs` and both `version` fields of the root `server.json`;
`npm test` checks the package, server and registry manifest versions, but does
not check the lockfile. Manually verify both lockfile version fields match.

Pushing an `mcp-v*` tag runs
[`publish-mcp.yml`](../.github/workflows/publish-mcp.yml), which publishes with
npm provenance. To publish from a laptop instead (for example the first
publish, before `npx agent-chaos-monkey-mcp` resolves), disable provenance —
`publishConfig.provenance` is `true` and fails outside CI:

```bash
cd mcp && npm test && npm publish --no-provenance
```

Then, from the repository root, list the server in the MCP registry (the npm
package must already exist, since the registry checks its `mcpName`):

The GitHub login must authenticate as `charles2ke` to publish under the
`io.github.charles2ke` personal namespace. Being a repository maintainer or
having npm publish access alone does not grant that namespace. See the
[registry authentication documentation](https://github.com/modelcontextprotocol/registry/blob/main/docs/modelcontextprotocol-io/authentication.mdx#personal-vs-organization-namespaces).

```bash
mcp-publisher validate && mcp-publisher login github && mcp-publisher publish
```
