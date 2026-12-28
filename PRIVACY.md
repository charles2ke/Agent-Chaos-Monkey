# Privacy Policy

Agent Chaos Monkey is an open-source tool that runs on your own machine. This policy covers the MCP server in `mcp/` and the Chaos API it connects to.

## What data is processed

- Experiment definitions, scenarios, chaos modes and assertions you pass to the tools are sent to the Chaos API at the base URL you configure with `CHAOS_API_URL` (default `http://localhost:5249`, your own machine).
- If you configure an agent endpoint under test, the Chaos API sends test requests to that endpoint. Only configure endpoints you are authorised to test.
- Tool results, including resilience reports and evaluator verdicts, are returned to your MCP client.

## Credentials

- Credentials for the agent under test are supplied only through the `CHAOS_AGENT_API_KEY` environment variable on the server. Experiment definitions containing credentials are rejected.
- Do not put API keys, passwords or tokens in experiment definitions, issues or reports.

## What we do not do

- The MCP server has no telemetry, analytics or advertising, and does not send your data to the project maintainers.
- The project does not collect, sell or share personal data. Anything you run against a hosted Chaos API or agent endpoint is subject to that operator's own privacy policy, so check it before sending sensitive data.

## Your responsibility

- You are responsible for the data in the experiments you run and for having permission to test the agents and endpoints you configure.
- Review resilience reports before sharing them, as they may contain request and response content from your tests.

## Contact

Questions: open an issue at https://github.com/charles2ke/Agent-Chaos-Monkey/issues
