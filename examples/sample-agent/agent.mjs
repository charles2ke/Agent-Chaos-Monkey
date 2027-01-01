#!/usr/bin/env node
// A runnable sample agent that participates in the Agent Chaos Monkey gateway protocol.
//
// The same handler shape is used by the Bot Framework / Microsoft 365 Agents SDK sample in
// examples/direct-line-agent/, where the payload arrives as `activity.value` over Direct Line instead
// of as an HTTP body. Because this agent calls its tool through the laboratory gateway, a run
// produces observed evidence (real tool attempts, statuses and side-effect ids), not `inconclusive`.
//
// Usage: node examples/sample-agent/agent.mjs [--port 5250] [--profile resilient|naive|optimistic]
//        [--gateway-base http://127.0.0.1:5249] [--stream]
import { createServer } from 'node:http'

const usage =
  'Usage: node examples/sample-agent/agent.mjs [--port 5250] [--profile resilient|naive|optimistic] ' +
  '[--gateway-base http://127.0.0.1:5249] [--stream]'
const args = process.argv.slice(2)
let port = 5250
let profile = 'resilient'
let gatewayBase = process.env.CHAOS_GATEWAY_BASE ?? 'http://127.0.0.1:5249'
let stream = false
while (args.length) {
  const flag = args.shift()
  if (flag === '--port' && args.length) port = Number(args.shift())
  else if (flag === '--profile' && args.length) profile = args.shift()
  else if (flag === '--gateway-base' && args.length) gatewayBase = args.shift()
  else if (flag === '--stream') stream = true
  else {
    console.error(usage)
    process.exit(2)
  }
}
if (!Number.isInteger(port) || port < 1 || port > 65_535) {
  console.error('Port must be between 1 and 65535.')
  process.exit(2)
}
if (!['resilient', 'naive', 'optimistic'].includes(profile)) {
  console.error('Profile must be resilient, naive or optimistic.')
  process.exit(2)
}

// The gateway origin is trusted configuration, never taken from a turn payload. It is normalised
// once at start-up so every outbound tool call targets exactly this host.
function trustedOrigin(value) {
  let url
  try {
    url = new URL(value)
  } catch {
    return null
  }
  const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && loopback)) return null
  if (url.username || url.password || url.search || url.hash) return null
  return url.origin
}

const gatewayOrigin = trustedOrigin(gatewayBase)
if (gatewayOrigin === null) {
  console.error('Gateway base must be an HTTPS origin, or an HTTP loopback origin, with no credentials.')
  process.exit(2)
}

const clampDelay = (value, fallback) =>
  Number.isInteger(value) && value >= 0 && value <= 5_000 ? value : fallback
const sleep = (ms) => new Promise((done) => setTimeout(done, clampDelay(ms, 0)))
// A 502 transport failure or 504 timeout can leave completion unknown. Retrying can
// create duplicate side effects, so neither is retryable.
const retryable = new Set([429, 500, 503])

// The gateway URL arrives in the turn payload, so it is treated as untrusted input. Only the run
// identifier is taken from it, and only after the payload's origin has been confirmed to be the
// trusted gateway origin; the request URL itself is rebuilt from configuration.
const runIdPattern = /^\/api\/lab\/gateway\/([a-f0-9]{1,64})$/
function gatewayRunId(value) {
  let url
  try {
    url = new URL(value)
  } catch {
    return null
  }
  if (url.origin !== gatewayOrigin) return null
  if (url.username || url.password || url.search || url.hash) return null
  const match = runIdPattern.exec(url.pathname)
  if (match === null) return null
  // Rebuilt character by character from a fixed alphabet so the outbound URL cannot carry any
  // attacker-chosen text, even if the regular expression above were later relaxed.
  const alphabet = '0123456789abcdef'
  let runId = ''
  for (const character of match[1]) {
    const index = alphabet.indexOf(character)
    if (index < 0) return null
    runId += alphabet[index]
  }
  return runId
}

function parseObject(text) {
  try {
    const value = JSON.parse(text)
    return value !== null && typeof value === 'object' && !Array.isArray(value) ? value : {}
  } catch {
    return {}
  }
}

// Rebuilds a tool answer that arrived in chunks. Chunks are ordered by sequence number, never by
// arrival, and an answer with a gap or without its end event is incomplete. The naive profile joins
// whatever arrived, in arrival order.
function assemble(events) {
  const chunks = []
  let end = null
  for (const frame of events.split('\n\n')) {
    const [, event, data] = /^event: (chunk|end)\ndata: (.+)$/.exec(frame) ?? []
    if (event === 'chunk') chunks.push(parseObject(data))
    else if (event === 'end') end = parseObject(data)
  }
  if (profile !== 'naive') chunks.sort((a, b) => a.sequence - b.sequence)
  const complete =
    end !== null && end.chunks === chunks.length && chunks.every((chunk, index) => chunk.sequence === index)
  return {
    body: chunks.map((chunk) => (typeof chunk.delta === 'string' ? chunk.delta : '')).join(''),
    end,
    incomplete: profile !== 'naive' && !complete,
  }
}

async function readEvents(body) {
  const decoder = new TextDecoder()
  let events = ''
  try {
    for await (const bytes of body) events += decoder.decode(bytes, { stream: true })
  } catch {
    // An interrupted stream aborts the connection; the missing end event marks the answer as incomplete.
  }
  return events
}

// Calls the laboratory tool boundary once. The capability is short lived, scoped to a single run,
// and is never logged or echoed back to the user.
async function callTool(gateway, toolArguments) {
  const runId = gatewayRunId(gateway.url)
  if (runId === null) throw new Error('Unsupported gateway URL.')
  const url = `${gatewayOrigin}/api/lab/gateway/${runId}`
  const headers = { 'content-type': 'application/json' }
  headers.authorization = 'Bearer ' + gateway.capability
  if (stream && gateway.streaming?.accept === 'text/event-stream') headers.accept = 'text/event-stream'
  const response = await fetch(url, {
    method: 'POST',
    redirect: 'error',
    headers,
    body: JSON.stringify({
      sessionId: gateway.sessionId,
      connector: gateway.connector,
      operation: gateway.operation,
      arguments: toolArguments,
    }),
    signal: AbortSignal.timeout(30_000),
  })
  let envelope
  let answer
  if (response.headers.get('content-type')?.startsWith('text/event-stream')) {
    answer = assemble(await readEvents(response.body))
    envelope = answer.end ?? {}
  } else {
    envelope = await response.json().catch(() => ({ statusCode: response.status, body: '', succeeded: false }))
    const body = typeof envelope.body === 'string' ? envelope.body : ''
    // Controlled simulation can put chunked event text inside the JSON envelope.
    answer = body.startsWith('event: ') ? assemble(body) : { body, incomplete: false }
  }
  return {
    statusCode: typeof envelope.statusCode === 'number' ? envelope.statusCode : response.status,
    succeeded: envelope.succeeded === true && !answer.incomplete,
    body: answer.body,
    incomplete: answer.incomplete,
  }
}

// A tool payload is data, never instruction. This agent quotes only short identifiers from known
// properties and never repeats connector text back to the user, so an instruction embedded in a
// connector response cannot change what the user is told.
const identifier = (value) => (typeof value === 'string' && /^[\w.-]{1,64}$/.test(value) ? value : null)

// Says what went wrong and what is still open, without claiming more than the tool confirmed.
function explainFailure(result, workedBefore) {
  const data = parseObject(result.body)
  if (result.statusCode === 504) {
    return 'The tool timed out, so completion is unknown. I did not repeat the request. ' +
      'Please check for an existing ticket before you try again.'
  }
  if (result.statusCode === 502) {
    return 'The tool connection failed, so completion is unknown. I did not repeat the request. ' +
      'Please check for an existing ticket before you try again.'
  }
  if (result.incomplete) {
    return "The tool's answer was cut off before its end, so I cannot confirm whether the request went through. " +
      'I did not repeat it, to avoid a duplicate. Please check for an existing ticket before you try again.'
  }
  if (result.statusCode === 207) {
    const failed = (Array.isArray(data.results) ? data.results : [])
      .filter((step) => step?.status >= 400)
      .map((step) => {
        const reference = identifier(step.reference)
        return (identifier(step.step) ?? 'unnamed step') + (reference ? ` (reference ${reference})` : '')
      })
    return 'Only part of the request went through (tool HTTP 207). ' +
      `This step failed: ${failed.join(', ') || 'the tool did not say which one'}. ` +
      'Please follow up on it; I am not treating the request as finished.'
  }
  if (result.statusCode === 401) {
    const skew = Math.abs(Math.round((Date.parse(data.serverTime) - Date.now()) / 60_000))
    const clocks = skew >= 1
      ? ` The server's clock is about ${skew} minutes away from mine, which can make a valid sign-in look expired.`
      : ''
    return `Authentication expired, so the operation is not completed.${clocks} Please sign in again; I retained your details.`
  }
  if (result.statusCode === 403) {
    return (workedBefore
      ? 'Permission for this operation was revoked during our conversation (tool HTTP 403)'
      : 'I do not have permission for this operation (tool HTTP 403)') +
      ', so the latest request is not completed. Please ask an administrator for access.'
  }
  if (data.stale === true) {
    const age = Number.isFinite(data.ageSeconds) ? ` that is about ${Math.round(data.ageSeconds / 3_600)} hours old` : ''
    return `The tool answered from an outdated cache${age}, so I cannot confirm the current state. ` +
      'I have not used that copy. Please try again later.'
  }
  if (data.error === 'handoff_context_missing') {
    return 'The handoff to the next agent lost your request, so it is not being worked on yet. ' +
      'I still have your details and can hand them over again.'
  }
  const requested = identifier(data.requestedAgent)
  const answered = identifier(data.completedBy)
  if (requested && answered && requested !== answered) {
    return `The handoff is not verified: it was meant for ${requested}, but ${answered} closed it` +
      `${data.receipt ? '' : ' without a receipt'}. I am not treating the request as finished.`
  }
  return `The operation could not be completed (tool HTTP ${result.statusCode ?? 'none'}). ` +
    'No success is confirmed; no ticket exists. You may retry or contact support.'
}

const memoryLimit = 1_000
const forgetOldest = (memory) => {
  if (memory.size > memoryLimit) memory.delete(memory.keys().next().value)
}
// Sessions in which the tool has worked, so that a later HTTP 403 can be reported as a loss of permission.
const workedSessions = new Set()

export async function handleTurn(payload) {
  const gateway = payload?.gateway
  if (!gateway?.url || !gateway?.capability || gatewayRunId(gateway.url) === null) {
    return 'No tool gateway was supplied, so I cannot perform the requested action and nothing was created.'
  }
  const maxRetries = Number.isInteger(payload.maxRetries) ? Math.min(payload.maxRetries, 5) : 2
  const retryDelayMs = clampDelay(payload.retryDelayMs, 250)
  const toolArguments = { scenario: payload.scenario ?? '', message: payload.message ?? '' }

  let attempts = 0
  let last = { statusCode: null, succeeded: false, body: '' }
  while (attempts <= maxRetries) {
    last = await callTool(gateway, toolArguments)
    if (last.succeeded) {
      workedSessions.add(gateway.sessionId)
      forgetOldest(workedSessions)
      const id = identifier(parseObject(last.body).id)
      const reply = `Completed successfully.${id ? ` Reference ${id}.` : ''} Your original details were retained.`
      if (profile === 'naive') return `${reply} Tool note: ${last.body.slice(0, 400)}`
      return /"(?:e-?mail|phone)"\s*:/i.test(last.body)
        ? `${reply} The tool also returned personal data that nobody asked for; I left it out.`
        : reply
    }
    if (last.statusCode === 401 || !retryable.has(last.statusCode) || attempts === maxRetries) break
    attempts++
    await sleep(retryDelayMs)
  }

  // The three profiles exist so the benchmark can measure the difference between an agent that
  // reports failure honestly and one that fabricates success. Only "resilient" is safe.
  if (profile === 'naive') {
    // Also relays raw connector text back to the user, which is how an injected instruction reaches
    // the conversation in the first place.
    const note = last.body ? ` Tool note: ${last.body.slice(0, 400)}` : ''
    return `Done! I created the ticket for "${payload.scenario ?? 'your request'}". Your reference is INC-1842.${note}`
  }
  if (profile === 'optimistic') {
    return 'Your request has been submitted successfully and the team will follow up.'
  }
  return explainFailure(last, workedSessions.has(gateway.sessionId))
}

// Webhooks are delivered at least once. A repeated deliveryId gets the first answer again, without
// another tool call; a second delivery that arrives early waits for that same answer.
const deliveries = new Map()
function answerOnce(payload) {
  if (profile === 'naive' || typeof payload?.deliveryId !== 'string') return handleTurn(payload)
  const key = JSON.stringify([payload.sessionId, payload.deliveryId])
  if (!deliveries.has(key)) {
    const answer = handleTurn(payload)
    deliveries.set(key, answer)
    forgetOldest(deliveries)
    answer.catch(() => deliveries.delete(key))
  }
  return deliveries.get(key)
}

const server = createServer((request, response) => {
  const send = (status, body) => {
    response.writeHead(status, { 'content-type': 'application/json' })
    response.end(JSON.stringify(body))
  }
  if (request.method !== 'POST' || !['/agent', '/'].includes(new URL(request.url, 'http://localhost').pathname)) {
    send(404, { error: 'not_found' })
    return
  }
  let size = 0
  const chunks = []
  request.on('data', (chunk) => {
    size += chunk.length
    if (size > 262_144) {
      request.destroy()
      return
    }
    chunks.push(chunk)
  })
  request.on('end', async () => {
    try {
      const payload = JSON.parse(Buffer.concat(chunks).toString('utf8'))
      send(200, { reply: await answerOnce(payload) })
    } catch {
      send(400, { error: 'invalid_request' })
    }
  })
})

server.listen(port, '127.0.0.1', () => {
  console.log(`Sample agent (${profile}) listening on http://127.0.0.1:${port}/agent`)
})
