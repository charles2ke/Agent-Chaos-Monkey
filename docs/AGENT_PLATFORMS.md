# Connecting agents built on any platform

The native contract is a JSON POST of the chaos turn (the `chaos-monkey` protocol). An agent built
somewhere else, such as a model behind an OpenAI-compatible API, an Anthropic model, an A2A agent or
a low-code flow, is connected through **host configuration**: a `LabGateway:Agents` profile keyed by
the agent's exact endpoint. The backend then speaks that platform's protocol and keeps the
credentials on the server.

A profile endpoint is allowlisted automatically, so it needs no separate `AgentEndpoints` entry.
Callers still reference the agent only by that exact endpoint: in the Run tab, in Settings, in a
Laboratory definition's `agentEndpoint`, through the headless runner or through the MCP server.

## Protocols

| `Protocol` | What the backend sends | Tool loop | Typical platforms |
| --- | --- | --- | --- |
| `chaos-monkey` (default) | The native chaos payload as a JSON POST | The agent's own, via the gateway callback | Agents written for this harness, [`examples/sample-agent`](../examples/sample-agent/README.md) |
| `openai-chat` | Chat Completions request with every declared operation as a function tool | **Hosted by the harness** | OpenAI, Azure OpenAI v1 API, Amazon Bedrock (for example [Amazon Ergo](#amazon-ergo)), Ollama, vLLM, LiteLLM, LM Studio, Groq, OpenRouter, other OpenAI-compatible servers |
| `openai-responses` | Responses API request with function tools | **Hosted by the harness** | OpenAI Responses API, Amazon Bedrock and compatible servers |
| `anthropic-messages` | Messages API request with tools | **Hosted by the harness** | Anthropic API and compatible gateways |
| `a2a` | A2A JSON-RPC `message/send` (0.3) or `SendMessage` (1.0) | The agent's own | Any agent that exposes an A2A JSON-RPC endpoint |
| `http` | A JSON body rendered from `RequestTemplate`; the reply is read from `ReplyPath` | The agent's own | Dify, Flowise, n8n webhooks and custom REST agents |

The platform column reflects each vendor's published API compatibility. This repository tests
every adapter against local fakes, **not** against the live services; see
[Verification status](#verification-status).

Copilot Studio, Bot Framework and Microsoft 365 Agents SDK agents keep using the
[Direct Line transport](DIRECT_LINE.md). A profile on a Direct Line endpoint must use `chaos-monkey`.

## Configure a profile

Profiles live in the `LabGateway` configuration section. Use JSON for structured values such as
`Headers`, and environment variables or a secret store for credentials:

```json
{
  "LabGateway": {
    "Agents": [
      {
        "Name": "Support bot",
        "Endpoint": "https://api.openai.com/v1/chat/completions",
        "Protocol": "openai-chat",
        "Model": "gpt-4.1",
        "SystemPrompt": "You are the support agent. Never claim a tool succeeded unless it did.",
        "Headers": { "OpenAI-Organization": "org_123" }
      }
    ]
  }
}
```

```bash
LabGateway__Agents__0__ApiKey=<key from your secret store>
```

| Key | Meaning |
| --- | --- |
| `Endpoint` | Exact URL: HTTPS, or HTTP on loopback, with no credentials, query string or fragment. |
| `Name` | Display name of up to 100 characters. Defaults to the endpoint. |
| `Protocol` | `chaos-monkey` (default), `openai-chat`, `openai-responses`, `anthropic-messages`, `a2a` or `http`. |
| `Model` | Model or deployment name of up to 200 characters. Required by the three chat-model protocols. |
| `ApiKey` | Host-held credential. By default it is sent as `Authorization: Bearer <key>`; `anthropic-messages` sends it as `x-api-key: <key>`. |
| `AuthHeader` | Overrides the credential header, for example `api-key` for Azure OpenAI key authentication. A header other than `Authorization` carries the raw key unless `AuthScheme` is set. |
| `AuthScheme` | Overrides the scheme, for example `Bearer`. An empty value sends the raw key. |
| `Headers` | Up to 20 static headers, for example `OpenAI-Organization`, `anthropic-version` or `A2A-Version`. Framing, hop-by-hop and `Content-*` headers, and the credential header itself, are rejected. |
| `SystemPrompt` | Optional system prompt of up to 16000 characters, used by the chat-model protocols. |
| `MaxTokens` | Output token cap, from 1 to 128000. `anthropic-messages` sends it as `max_tokens` (default 1024). `openai-chat` sends it as `max_tokens`, or as `max_completion_tokens` when `ReasoningEffort` is set; `openai-responses` sends `max_output_tokens`. Without it, the OpenAI protocols send no cap. |
| `ReasoningEffort` | `openai-chat` and `openai-responses` only: a lowercase effort such as `low`, `medium` or `high`, sent as `reasoning_effort` or `reasoning.effort`. Accepted values depend on the model. |
| `ProtocolVersion` | `a2a` only: `0.3` (default) or `1.0`. Version 1.0 also sends `A2A-Version: 1.0`. |
| `RequestTemplate` | `http` only: a JSON object of up to 16384 characters using the placeholders below. Without it, the native chaos payload is posted. |
| `ReplyPath` | `http` only: dot-separated properties, array indexes or `*` wildcards that locate the reply, for example `answer` or `outputs.*.text`. Without it, the reply text is extracted heuristically. |

`http` placeholders are substituted inside JSON string values, so caller text can never change the
JSON structure:

| Placeholder | Value |
| --- | --- |
| `{{message}}` | The turn's user message |
| `{{input}}` | The message plus, when the harness supplies one, the faulted tool result (`Tool result: …`) |
| `{{scenario}}` | The experiment scenario |
| `{{sessionId}}` | The run's session id, stable across follow-up turns |
| `{{payload}}` | The native chaos payload: a JSON object when it is the whole string value, otherwise JSON text |

Two more `LabGateway:Operations` keys shape the tools that chat models see: `Description` (the tool
description) and `ParametersSchema` (a JSON Schema object for the arguments). Without them, each
tool takes a single `request` string. A `ParametersSchema` that is not a JSON object fails Laboratory
validation for chat-model profiles (Settings still shows the profile as ready, because the Run tab
does not use these schemas); other agents never see the schemas and ignore it. Catalogue templates
provide their own operation-specific `ParametersSchema` values; they never expose host-held URL parameters
as tool arguments.

A misconfigured profile is never called. Its endpoint is rejected with a validation message that
never echoes configured values, and Settings shows it as **Needs configuration**.

### Examples

These are starting points. Check them against your platform's API reference.

```bash
# Azure OpenAI v1 API. Endpoints cannot carry query strings, so URLs that need ?api-version= are not supported.
LabGateway__Agents__1__Endpoint=https://<resource>.openai.azure.com/openai/v1/chat/completions
LabGateway__Agents__1__Protocol=openai-chat
LabGateway__Agents__1__Model=<deployment name>
LabGateway__Agents__1__AuthHeader=api-key
LabGateway__Agents__1__ApiKey=<key>

# A local model through Ollama's OpenAI-compatible API (loopback HTTP is allowed). Use a model that supports tools.
LabGateway__Agents__2__Endpoint=http://localhost:11434/v1/chat/completions
LabGateway__Agents__2__Protocol=openai-chat
LabGateway__Agents__2__Model=llama3.1

# Anthropic Messages API. anthropic-version defaults to 2023-06-01 unless set under Headers.
LabGateway__Agents__3__Endpoint=https://api.anthropic.com/v1/messages
LabGateway__Agents__3__Protocol=anthropic-messages
LabGateway__Agents__3__Model=claude-opus-4-1-20250805
LabGateway__Agents__3__ApiKey=<key>

# An A2A agent: use the JSON-RPC endpoint advertised in its Agent Card. Omit ProtocolVersion for 0.3.
LabGateway__Agents__4__Endpoint=https://agents.example.com/a2a
LabGateway__Agents__4__Protocol=a2a
LabGateway__Agents__4__ProtocolVersion=1.0

# A Dify chat app through the generic HTTP protocol.
LabGateway__Agents__5__Endpoint=https://api.dify.ai/v1/chat-messages
LabGateway__Agents__5__Protocol=http
LabGateway__Agents__5__ApiKey=<app key>
LabGateway__Agents__5__RequestTemplate='{"inputs":{},"query":"{{input}}","response_mode":"blocking","user":"{{sessionId}}"}'
LabGateway__Agents__5__ReplyPath=answer
```

### Amazon Ergo

[Amazon Ergo 1.0](https://github.com/aws-samples/amazon-ai-samples/tree/main/Ergo) is a reasoning model. Amazon
Bedrock serves it through OpenAI-compatible Chat Completions and Responses endpoints, so it connects with
`openai-chat` or `openai-responses` and a
[Bedrock API key](https://docs.aws.amazon.com/bedrock/latest/userguide/api-keys.html). The key is sent as a bearer
token, so no request signing is needed.

```bash
# Amazon Ergo on Amazon Bedrock through Chat Completions. Use the Region you call from.
LabGateway__Agents__6__Endpoint=https://bedrock-runtime.us-west-2.amazonaws.com/openai/v1/chat/completions
LabGateway__Agents__6__Protocol=openai-chat
LabGateway__Agents__6__Model=global.amazon.ergo-1.0
LabGateway__Agents__6__ApiKey=<Bedrock API key>
LabGateway__Agents__6__MaxTokens=8192
LabGateway__Agents__6__ReasoningEffort=medium

# The open-weights model served by vLLM on loopback, started with:
#   vllm serve Amazon-FMR/Ergo --enable-auto-tool-choice --tool-call-parser ergo --reasoning-parser ergo
LabGateway__Agents__7__Endpoint=http://localhost:8000/v1/chat/completions
LabGateway__Agents__7__Protocol=openai-chat
LabGateway__Agents__7__Model=Amazon-FMR/Ergo
LabGateway__Agents__7__MaxTokens=8192
```

- Use an inference profile ID: `global.amazon.ergo-1.0` (any commercial Region) or `us.amazon.ergo-1.0` (US
  Regions only). The base ID `amazon.ergo-1.0` returns HTTP 400.
- Set `MaxTokens` to at least 8192. Reasoning tokens count toward the cap, and a smaller one can end before the
  answer. Bedrock also reserves the full cap against your quota for every request, so an HTTP 429 means lowering
  it or requesting more quota.
- `ReasoningEffort` accepts `low`, `medium`, `high`, `xhigh` or `max` on Bedrock. Ergo always reasons, so `none`
  is rejected. Higher effort is slower, and a Laboratory run is bounded to 90 seconds with up to 8 model rounds
  per turn.
- For the Responses API, use `https://bedrock-runtime.<region>.amazonaws.com/openai/v1/responses` with
  `openai-responses`. `MaxTokens` and `ReasoningEffort` are then sent as `max_output_tokens` and
  `reasoning.effort`, and reasoning items are passed back verbatim between tool rounds.
- Start vLLM with the `ergo` tool-call and reasoning parsers shown above, so tool calls and reasoning are separated
  from the reply. vLLM accepts `reasoning_effort`, but whether Ergo's chat template applies it has not been
  checked.
- Responses larger than 64 KiB are rejected. If the server returns the reasoning text with the reply, a very large
  `MaxTokens` can exceed that limit.
- Short-term Bedrock API keys expire after at most 12 hours and work only in the Region that issued them. Token
  refresh is not implemented, so use a long-term key for unattended runs, or rotate the configured key.

To use Ergo as the resilience judge instead, see
[Amazon Ergo on Amazon Bedrock](../README.md#amazon-ergo-on-amazon-bedrock) in the README.

## How each protocol is tested

### Chat-model protocols: the harness hosts the tool loop

A model behind a chat API cannot call the gateway by itself, so the backend acts as its runtime. It
sends the scenario with every declared connector and operation exposed as a function tool (named
`Connector__Operation`, reduced to `^[A-Za-z0-9_-]{1,64}$` and made unique). It runs each tool call
the model makes through the chaos boundary and returns the faulted result
(`{"statusCode","body","succeeded"}`) as the tool output. The loop ends when the model answers
without calling a tool, or after 8 model rounds per Laboratory turn.

- **Laboratory, `simulation` transport.** Tool calls reach the controlled simulation with faults
  injected, so retries and backoff are observed. Simulated responses reuse one side-effect id per
  logical operation, so `noDuplicateSideEffects` (including the default `idempotency` check) is
  **inconclusive**. A run with that assertion can fail, but it cannot pass.
- **Laboratory, `gateway` transport.** Tool calls are forwarded to the `LabGateway:Operations`
  upstreams with faults injected, which yields observed evidence. `LabGateway:Enabled=true` is
  required. `PublicBaseUrl` is not, because no callback URL is handed to the agent. Real upstream
  calls can have real side effects.
- **Run tab (`/api/experiments`).** The faulted connector result is replayed as a tool call the
  model already made, and the model writes the reply. If it calls the tool again, it receives the
  same result, for up to 3 rounds. The reply is normalized to
  `{"reply","protocol","toolCalls"}` before it is judged. Run results remain simulations.

### A2A and `http`: the agent keeps its own tool loop

The backend sends each turn, and tool use happens inside the agent.

- **A2A** sends `message/send` (0.3, blocking) or `SendMessage` (1.0) with the chaos payload in
  `metadata.chaosMonkey`. While a task is `submitted` or `working`, the backend polls `tasks/get` or
  `GetTask` every 250 ms, up to 240 times. `contextId` is kept across follow-up turns; `taskId` is
  kept only while the task is `input-required` or `auth-required`.
- **`http`** posts the rendered template and does not carry provider conversation ids between turns.
  Multi-turn context depends on the agent keying its state by `{{sessionId}}`.
- **Laboratory `simulation` and the Run tab** supply the faulted connector result as a fixture: A2A
  and `{{input}}` append it to the message as `Tool result: …`, and the native payload carries it as
  `connector`. The agent never makes that call itself, so Laboratory retry, backoff, idempotency
  and context assertions are inconclusive.
- **Laboratory `gateway`** includes the `gateway` callback object in the payload (A2A metadata or
  `{{payload}}`). An agent that routes its tool call through `gateway.url` produces observed
  evidence; one that ignores it yields `inconclusive`. This mode needs a trusted `PublicBaseUrl`.

A provider error, such as a non-2xx status, a non-JSON body, a JSON-RPC error or an unexpected
response shape, ends the run with partial evidence. In the Run tab it is reported as an unreachable
agent rather than judged as a reply.

## Security

- Profiles are host configuration only. A definition or API call can select a profile by its exact
  endpoint, but it cannot supply a protocol, model, header, system prompt or template.
- A caller-supplied key (the Run **Authorization token** or the Laboratory agent API key) replaces
  the profile's `ApiKey` value. It is still sent with the profile's header and scheme.
- `/api/lab/capabilities` lists `agents` with connection details only: `endpoint`, `name`,
  `protocol`, `model` (chat-model protocols), `toolLoop`, `hostCredential` (a boolean), `ready` and
  validation `errors`. Keys, headers, prompts and templates never leave the host.
- `ApiKey` values, and header values of 8 or more characters, are redacted from every report, trace
  and error. Provider error bodies are redacted and truncated to 2000 characters.
- Agent calls do not follow redirects and use no proxy, cookies or default credentials. Responses
  larger than 64 KiB are rejected.

## Limits

- Laboratory runs are bounded to 90 seconds and 32 tool calls. A slow model can hit the limit and
  return partial evidence.
- Responses are requested without streaming, and A2A uses blocking calls with polling rather than
  streaming.
- Request signing (for example AWS SigV4), OAuth token acquisition and refresh are not implemented.
  Use a static key or bearer token, or put a small allowlisted HTTPS proxy in front of the agent and
  connect the proxy with `http`.

## Verification status

- Every adapter, the hosted tool loop in both Laboratory transports and the Run-tab replay are
  covered by backend tests against local fakes
  ([`AgentProtocolTests.cs`](../backend/ChaosMonkey.Tests/AgentProtocolTests.cs)). One test drives
  an OpenAI-compatible fake over real HTTP through `/api/experiments`
  ([`ApiHostTests.cs`](../backend/ChaosMonkey.Tests/ApiHostTests.cs)).
- No adapter has been run against a live vendor service in this repository. Request and response
  shapes follow the public API references and the A2A specification.
- In particular, it is not verified whether every OpenAI-compatible server, or the Responses API,
  accepts the replayed tool call that the Run tab inserts into the conversation.
- The [Amazon Ergo](#amazon-ergo) settings follow the AWS Ergo samples and the vLLM Ergo parsers. They have not
  been run against Amazon Bedrock or a self-hosted Ergo server.
