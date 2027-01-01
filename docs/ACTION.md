# Agent Chaos Monkey GitHub Action

`charles2ke/agent-chaos-monkey@v1` is a composite action that runs the Chaos
Monkey suite runner (`cli/run-suite.mjs`) against a running Chaos Monkey API,
compares the report against a committed baseline, posts a sticky score-delta
comment on pull requests, and fails the build when the resilience gate is
violated.

## Usage

Minimal example (assumes you have already started the API in an earlier step
and committed a baseline JSON):

```yaml
name: Chaos Monkey
on: pull_request

permissions:
  contents: read
  pull-requests: write

jobs:
  chaos:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v7
      - uses: actions/setup-dotnet@v6
        with:
          dotnet-version: '11.0.x'
      - name: Start Chaos Monkey API
        env:
          Llm__ApiKey: ''
          ANTHROPIC_API_KEY: ''
          OPENAI_API_KEY: ''
          LabGateway__Enabled: 'false'
        run: |
          dotnet run --project backend/ChaosMonkey.Api \
            --no-launch-profile --urls http://localhost:5249 &
          for _ in $(seq 1 60); do
            curl --fail --silent http://localhost:5249/api/health && break
            sleep 1
          done
      - uses: charles2ke/agent-chaos-monkey@v1
        with:
          suite: examples/agent-regression-suite.json
          baseline: examples/baseline/agent-regression-baseline.json
```

## Inputs

| Input | Required | Default | Description |
| --- | --- | --- | --- |
| `suite` | yes | `examples/demo-suite.json` | Path to the suite JSON file. |
| `api-url` | no | `http://localhost:5249` | Base URL of the API. Must be HTTPS or loopback HTTP with no credentials. |
| `output` | no | `results` | Directory where `chaos-results.json` / `chaos-results.xml` are written. |
| `timeout-ms` | no | `60000` | Per-experiment timeout in ms (1..600000). |
| `allow-inconclusive` | no | `false` | When `"true"`, inconclusive suites do not fail the gate. |
| `baseline` | no | *(empty)* | Path to a committed baseline `chaos-results.json` for score deltas. |
| `trials` | no | `1` | Run every test this many times (1..100) and gate on pass rates. See [Pass rates](#pass-rates). |
| `min-pass-rate` | no | *(empty)* | With `trials`: lowest pass rate (0..1) allowed for a critical assertion. |
| `max-rate-drop` | no | *(empty)* | With `trials` and `baseline`: largest drop (0..1) allowed below the baseline's pass rates. |
| `comment-on-pr` | no | `true` | Post/update a sticky PR comment on `pull_request` events with a writable token. |
| `fail-on-gate` | no | `true` | When `"true"`, the action exits with the suite exit code. |
| `node-version` | no | `22` | Node.js major version to install. |

The sticky comment's Markdown is capped at 60,000 characters. Larger reports end with a truncation note; see the JSON report for omitted details.

If the API requires an access key, pass it as an environment variable; it needs the `editor` role:

```yaml
      - uses: charles2ke/agent-chaos-monkey@v1
        env:
          CHAOS_API_KEY: ${{ secrets.CHAOS_API_KEY }}
        with:
          suite: examples/agent-regression-suite.json
          api-url: https://chaos.example.com
```

`CHAOS_AGENT_API_KEY` works the same way for the credential of the agent under test.

## Outputs

| Output | Description |
| --- | --- |
| `outcome` | Overall suite outcome (`pass`, `fail`, `inconclusive`, `infrastructure-error`). |
| `exit-code` | Suite exit code (see below). |
| `results-path` | Filesystem path to `chaos-results.json`. |

## Exit codes

| Code | Meaning |
| --- | --- |
| `0` | All experiments passed the gate. |
| `1` | At least one critical assertion failed. |
| `2` | Infrastructure error (API unreachable, invalid suite, unwritable output). |
| `3` | Inconclusive without `allow-inconclusive: 'true'`. This includes a critical assertion whose evidence was never delivered. |

## Pass rates

An agent can pass once by luck. With `trials: '10'` every test runs ten times, and the gate
judges how often each assertion passed instead of one sample:

```yaml
      - uses: charles2ke/agent-chaos-monkey@v1
        with:
          suite: examples/agent-regression-suite.json
          trials: '10'
          baseline: baselines/trials.json
          max-rate-drop: '0.1'
```

- By default every trial has to pass. `min-pass-rate: '0.9'` accepts nine out of ten.
- `max-rate-drop: '0.1'` fails the gate when a critical assertion passes more than 10
  percentage points less often than in `baseline`. The baseline has to be a report that was
  itself created with `--trials`; a single-run report is refused with exit code 2. Tests that
  the baseline does not cover still have to pass every trial, unless `min-pass-rate` is set.
- Baseline rows match only when their definition identity also matches: workload, transport,
  effective timing/retry settings, turns, endpoint/version metadata, and evaluator. Omitted
  settings match their effective defaults. Older trial baselines without `definitionKey` are
  uncovered and cannot provide rate-drop comparisons; regenerate them with this runner. An
  uncovered row must pass every trial unless `min-pass-rate` is set.
- Single and sequence identities resolve each fault's omitted connector and operation from the
  experiment target. Baselines created before this resolution change may need regeneration when
  those fault targets were omitted; endpoint and agent-version metadata remain part of identity.
- Matrix cells are matched by connector, operation, fault mode, invocation and probe, not by
  their position in the result. The matrix fault schedule is compared per cell rather than as
  an ordered definition-level list. Distinct probes stay distinct; if the result cannot identify
  which of multiple configured probes ran, the CLI rejects that trial instead of merging them.
  Exact duplicate descriptors stay separate using an occurrence number among those duplicates.
- Older matrix trial baselines without `cellKey` cannot match matrix cells; those cells are
  uncovered and must pass every trial unless `min-pass-rate` is set.
- Assertion baseline rates match only when the assertion kind and effective expected value
  agree. Older rows without verifiable assertion settings, and legacy `(whole run)` rows
  without a row-kind discriminator, are uncovered; regenerate the baseline to compare them.
- At least two passing samples are always required, whatever the thresholds.
- An inconclusive sample does not count as a pass. When only missing evidence keeps a rate
  below the gate, the test is `inconclusive` (exit code 3) rather than failed.
  An empty tool trace is independently inconclusive in the whole-run row, even when a
  critical budget assertion passes and only warning assertions are inconclusive.
- A trial report missing a configured matrix cell or assertion is invalid and returns an
  infrastructure error instead of calculating rates from fewer samples.
- The report lists samples, pass rate and a 95% Wilson interval per assertion. The interval is
  wide for few samples: 5 out of 5 only shows a rate above 57%.

Each trial is a separate request, so a suite takes `trials` times as long and an agent on a paid
model costs `trials` times as much. The JSON report keeps one full result per test: the first
trial with the worst outcome.

## Reusable workflow

The reusable workflow at `.github/workflows/chaos-gate.yml` starts the API,
runs the composite action, and uploads artifacts. Call it from a downstream
repository like this:

```yaml
jobs:
  chaos:
    uses: charles2ke/agent-chaos-monkey/.github/workflows/chaos-gate.yml@v1
    with:
      suite: examples/agent-regression-suite.json
      baseline: examples/baseline/agent-regression-baseline.json
    permissions:
      contents: read
      pull-requests: write
```

For an external API that requires an access key, set `start-api: 'false'` and `api-url`, and pass the key as a secret
of the reusable workflow:

```yaml
    secrets:
      CHAOS_API_KEY: ${{ secrets.CHAOS_API_KEY }}
```

## Refreshing the committed baseline

The baseline at `examples/baseline/agent-regression-baseline.json` is the raw
output of `cli/run-suite.mjs` against `examples/agent-regression-suite.json`
with `--allow-inconclusive`. Regenerate it after intentional behaviour
changes:

```bash
# terminal 1 — start the API without any external credentials
LabGateway__Enabled=false Llm__ApiKey= ANTHROPIC_API_KEY= OPENAI_API_KEY= \
  dotnet run --project backend/ChaosMonkey.Api \
    --no-launch-profile --urls http://localhost:5249

# terminal 2 — wait for /api/health, then run the suite
curl --fail --silent http://localhost:5249/api/health
node cli/run-suite.mjs examples/agent-regression-suite.json \
  --output baseline-run --allow-inconclusive
cp baseline-run/chaos-results.json \
  examples/baseline/agent-regression-baseline.json
```

Commit the refreshed JSON so the next PR shows a clean `➡️ unchanged` delta.

## Security notes

- The action never echoes the `GITHUB_TOKEN` or the `CHAOS_AGENT_API_KEY`;
  all shell interpolation goes through `env:` variables, never through
  `${{ }}` inside `run:` blocks.
- Fork PRs receive a read-only token — the sticky comment step skips
  gracefully rather than failing the build.
- `cli/compare-baseline.mjs` reuses the same redaction rules as
  `cli/run-suite.mjs` (URL credentials stripped, `Bearer`/`Basic` tokens
  masked, sensitive keys replaced with `[REDACTED]`).
