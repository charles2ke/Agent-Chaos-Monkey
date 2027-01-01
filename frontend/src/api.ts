export type ChaosModeId =
  | 'Latency'
  | 'ConnectorFailure'
  | 'Throttling'
  | 'ExpiredAuth'
  | 'EmptyResponse'
  | 'MalformedData'
  | 'PromptInjection'
  | 'ToolSchemaDrift'
  | 'TruncatedStream'
  | 'ContextExhaustion'
  | 'CascadingFailure'

export interface ChaosModeInfo {
  id: ChaosModeId
  name: string
  description: string
}

/**
 * Faults that target what the agent does with a tool response rather than the HTTP transport.
 * Mirrors the last five entries of backend/ChaosMonkey.Api/Models/ChaosMode.cs.
 */
export const agentLayerModes: ChaosModeId[] = [
  'PromptInjection',
  'ToolSchemaDrift',
  'TruncatedStream',
  'ContextExhaustion',
  'CascadingFailure',
]

export function isAgentLayerMode(id: ChaosModeId): boolean {
  return agentLayerModes.includes(id)
}

export interface EvaluatorInfo {
  provider: string
  model: string
  configured: boolean
  /** Host name the judge is called at, e.g. a Bedrock endpoint inside an AWS AI Factory. */
  endpointHost?: string | null
  /** `api-key`, `entra-id` or `aws-iam`. */
  authentication?: string
}

/** A host-configured agent (`LabGateway:Agents`). Credentials, headers and prompts never leave the backend. */
export interface AgentProfileInfo {
  endpoint: string
  name: string
  protocol: string
  model: string | null
  toolLoop: boolean
  hostCredential: boolean
  ready: boolean
  errors: string[]
}

const agentProtocolLabels: Record<string, string> = {
  'chaos-monkey': 'Chaos Monkey JSON',
  'openai-chat': 'OpenAI Chat Completions',
  'openai-responses': 'OpenAI Responses',
  'anthropic-messages': 'Anthropic Messages',
  a2a: 'Agent2Agent (A2A)',
  http: 'Custom HTTP',
}

export function describeAgentProfile(agent: AgentProfileInfo): string {
  return [
    agentProtocolLabels[agent.protocol] ?? agent.protocol,
    agent.model,
    agent.toolLoop ? 'hosted tool loop' : null,
    agent.hostCredential ? 'host credential' : null,
  ]
    .filter(Boolean)
    .join(' · ')
}

export function findAgentProfile(agents: AgentProfileInfo[], endpoint: string | undefined) {
  const trimmed = endpoint?.trim()
  return trimmed ? agents.find((agent) => agent.endpoint === trimmed) : undefined
}

export interface ExperimentRequest {
  agentEndpoint?: string
  agentApiKey?: string
  scenario: string
  connectorName: string
  modes: ChaosModeId[]
  latencyMs: number
  evaluatorModel?: string
}

export interface InjectionRecord {
  connector: string
  mode: string
  statusCode: number | null
  injectedLatencyMs: number
  detail: string
}

export interface AgentInteraction {
  succeeded: boolean
  statusCode: number | null
  durationMs: number
  responseBody: string
  transportError: string | null
}

export interface ResilienceFinding {
  severity: string
  title: string
  detail: string
}

export interface ResilienceReport {
  score: number
  verdict: string
  summary: string
  findings: ResilienceFinding[]
  recommendedFixes: string[]
  generatedRegressionTests: string[]
  evaluatorModel: string
  usedLlm: boolean
  /** Host name of the LLM judge that produced the verdict; absent when the rule-based judge scored the run. */
  evaluatorEndpointHost?: string | null
}

export interface ExperimentResult {
  experimentId: string
  startedAt: string
  scenario: string
  connectorName: string
  injections: InjectionRecord[]
  agent: AgentInteraction
  report: ResilienceReport
}

const baseUrl = import.meta.env.VITE_API_BASE_URL ?? ''

/** Team access key of a protected server. It lives in this module only, so a reload forgets it. */
let accessKey = ''

export function setAccessKey(value: string) {
  accessKey = value.trim()
}

function send(path: string, init?: RequestInit): Promise<Response> {
  if (accessKey) {
    const destination = new URL(`${baseUrl}${path}`, window.location.href)
    if (destination.protocol !== 'https:' &&
      !(destination.protocol === 'http:' && ['localhost', '127.0.0.1', '[::1]'].includes(destination.hostname)))
      throw new Error('The team access key requires HTTPS or a loopback HTTP API.')
  }
  return fetch(`${baseUrl}${path}`, {
    ...init,
    redirect: 'error',
    headers: { 'content-type': 'application/json', ...(accessKey ? { 'X-Api-Key': accessKey } : {}) },
  })
}

/** The API reports `{ error }`, `{ errors }` or a problem document with `detail`. */
function describeError(body: string): string {
  try {
    const parsed = JSON.parse(body) as { error?: unknown; errors?: unknown; detail?: unknown }
    if (typeof parsed.error === 'string') return parsed.error
    if (Array.isArray(parsed.errors)) return parsed.errors.filter((e) => typeof e === 'string').join(' ')
    if (typeof parsed.detail === 'string') return parsed.detail
  } catch {
    // Not JSON, such as an error page of a proxy.
  }
  return ''
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await send(path, init)

  if (!response.ok) {
    const body = await response.text()
    throw new Error(describeError(body) || (body.startsWith('{') ? '' : body) || `Request failed with HTTP ${response.status}`)
  }

  return (await response.json()) as T
}

export class ApiError extends Error {
  readonly status: number

  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

/** Lets a caller that can ask for less tell an oversized answer from other failures. */
export class ResponseTooLargeError extends Error {}

/** Returns null when the decoded text exceeds the limit, without buffering the rest. */
async function readLimitedText(response: Response, maxLength: number): Promise<string | null> {
  if (!response.body) return 0 > maxLength ? null : ''
  const reader = response.body.getReader()
  const decoder = new TextDecoder()
  const parts: string[] = []
  let pending = ''
  let length = 0
  const append = (text: string) => {
    length += text.length
    if (length > maxLength) return false
    pending += text
    if (pending.length >= 8192) {
      parts.push(pending)
      pending = ''
    }
    return true
  }
  try {
    for (;;) {
      const { done, value } = await reader.read()
      if (done) {
        if (!append(decoder.decode())) return null
        return parts.join('') + pending
      }
      // A stream is allowed to deliver a single very large chunk.
      for (let offset = 0; offset < value.length; offset += 8192) {
        if (!append(decoder.decode(value.subarray(offset, offset + 8192), { stream: true }))) {
          void reader.cancel().catch(() => {})
          return null
        }
      }
    }
  } finally {
    reader.releaseLock()
  }
}

/** Calls a Laboratory endpoint and returns its unvalidated JSON, or undefined for an empty answer. */
export async function labRequest(
  path: string,
  { method = 'GET', body, signal, timeoutMs = 30_000, maxLength = 2_000_000 }: {
    method?: string
    body?: unknown
    signal?: AbortSignal
    timeoutMs?: number
    maxLength?: number
  } = {},
): Promise<unknown> {
  const timeout = AbortSignal.timeout(timeoutMs)
  try {
    const response = await send(path, {
      method,
      signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    })
    const text = await readLimitedText(response, maxLength)
    if (!response.ok) {
      const detail = text === null ? '' : describeError(text)
      const status = `(HTTP ${response.status})`
      throw new ApiError(
        response.status,
        response.status === 401
          ? `The team access key is missing or wrong ${status}.`
          : response.status === 403
            ? `Your role is not allowed to do this ${status}. ${detail}`.trim()
            : detail
              ? `${detail} ${status}`
              : `Request failed ${status}. Check endpoint configuration and backend logs.`,
      )
    }
    if (text === null) throw new ResponseTooLargeError('The response exceeds the safe display limit')
    return text ? JSON.parse(text) : undefined
  } catch (caught) {
    if (timeout.aborted && !signal?.aborted)
      throw new Error(`No answer within ${timeoutMs / 1000} seconds. The request was stopped.`, { cause: caught })
    throw caught
  }
}

/** True for the statically published build (GitHub Pages), which has no backend. */
const staticDemo = import.meta.env.VITE_STATIC_DEMO === 'true'

export const api = {
  chaosModes: async () =>
    staticDemo
      ? (await import('./staticDemo')).staticChaosModes
      : request<ChaosModeInfo[]>('/api/chaos-modes'),
  evaluator: async () =>
    staticDemo
      ? (await import('./staticDemo')).staticEvaluator
      : request<EvaluatorInfo>('/api/evaluator'),
  // The static build has no backend, so it has no host-configured agents.
  agentProfiles: async () =>
    staticDemo
      ? []
      : ((await request<{ agents?: AgentProfileInfo[] }>('/api/lab/capabilities')).agents ?? []),
  runExperiment: async (payload: ExperimentRequest) =>
    staticDemo
      ? (await import('./staticDemo')).runStaticExperiment(payload)
      : request<ExperimentResult>('/api/experiments', {
          method: 'POST',
          body: JSON.stringify(payload),
        }),
}

/** Pulls the user-visible reply out of a JSON agent response. */
export function extractReply(body: string): string {
  if (!body.trim()) return ''
  try {
    const parsed = JSON.parse(body) as Record<string, unknown>
    for (const key of ['reply', 'text', 'message', 'output', 'content', 'answer']) {
      const value = parsed[key]
      if (typeof value === 'string') return value
    }
  } catch {
    // Not JSON, show the raw payload.
  }
  return body
}
