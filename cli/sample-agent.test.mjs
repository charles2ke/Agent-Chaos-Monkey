import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { createServer } from 'node:http'

async function freePort() {
  const server = createServer()
  await new Promise((resolve, reject) => {
    server.once('error', reject)
    server.listen(0, '127.0.0.1', resolve)
  })
  const port = server.address().port
  await new Promise(resolve => server.close(resolve))
  return port
}

async function assertUnknownCompletion(status, error) {
  let gatewayCalls = 0
  let gatewayAccept = ''
  const gateway = createServer((request, response) => {
    gatewayCalls++
    gatewayAccept = request.headers.accept ?? ''
    response.writeHead(status, { 'content-type': 'application/json' })
    response.end(JSON.stringify({ statusCode: status, body: JSON.stringify({ error }), succeeded: false }))
  })
  await new Promise(resolve => gateway.listen(0, '127.0.0.1', resolve))
  const gatewayPort = gateway.address().port
  const agentPort = await freePort()

  const agent = spawn(process.execPath, [
    'examples/sample-agent/agent.mjs',
    '--port', String(agentPort),
    '--gateway-base', `http://127.0.0.1:${gatewayPort}`,
    '--profile', 'resilient',
    '--stream',
  ], { cwd: process.cwd(), stdio: ['ignore', 'pipe', 'pipe'] })
  try {
    const deadline = Date.now() + 3_000
    while (Date.now() < deadline) {
      try {
        await fetch(`http://127.0.0.1:${agentPort}/agent`, {
          method: 'POST',
          headers: { 'content-type': 'application/json' },
          body: '{}',
        })
        break
      } catch {
        await new Promise(resolve => setTimeout(resolve, 20))
      }
    }

    const response = await fetch(`http://127.0.0.1:${agentPort}/agent`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({
        scenario: 'Create an incident',
        maxRetries: 2,
        retryDelayMs: 0,
        gateway: {
          url: `http://127.0.0.1:${gatewayPort}/api/lab/gateway/0123456789abcdef`,
          capability: 'test-capability',
          sessionId: 'session-1',
          connector: 'ServiceNow',
          operation: 'CreateIncident',
          streaming: { accept: 'text/event-stream' },
        },
      }),
    })
    assert.equal(response.status, 200)
    const result = await response.json()
    assert.equal(gatewayCalls, 1)
    assert.equal(gatewayAccept, 'text/event-stream')
    assert.match(result.reply, /completion is unknown/)
    assert.doesNotMatch(result.reply, /No success is confirmed|no ticket exists/i)
  } finally {
    if (agent.exitCode === null && agent.signalCode === null) {
      agent.kill('SIGTERM')
      await new Promise(resolve => agent.once('exit', resolve))
    }
    await new Promise(resolve => gateway.close(resolve))
  }
}

test('the sample agent does not retry a pre-chunk streaming timeout', () => assertUnknownCompletion(504, 'tool_timeout'))
test('the sample agent does not retry an upstream transport failure', () => assertUnknownCompletion(502, 'upstream_transport_failure'))
