import { readFile } from 'node:fs/promises'
import { readFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'
import test from 'node:test'
import { Client } from '@modelcontextprotocol/sdk/client/index.js'
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js'
import { containsCredentials, parseApiUrl, redact } from './api.mjs'

test('parseApiUrl rejects credentials and plaintext remote hosts', () => {
  assert.equal(parseApiUrl('http://localhost:5249').hostname, 'localhost')
  assert.equal(parseApiUrl('https://chaos.example.com').protocol, 'https:')
  for (const value of ['http://chaos.example.com', 'https://' + 'user' + ':' + 'pw' + '@' + 'chaos.example.com', 'https://x.test/?k=v']) {
    assert.throws(() => parseApiUrl(value), /HTTPS/)
  }
})

// Secret-shaped literals are assembled at runtime so the fixtures never look like real credentials.
test('redact removes tokens, credential keys and URL secrets', () => {
  const output = redact(
    { agentApiKey: 'secret-value', note: `Authorization: ${'Bear'+'er'} abc123`, url: 'https://' + 'user' + ':' + 'pw' + '@' + 'x.test/a?token=1' },
    'secret-value',
  )
  assert.equal(output.agentApiKey, '[REDACTED]')
  assert.ok(!JSON.stringify(output).includes('secret-value'))
  assert.equal(output.url, 'https://x.test/a')
})

test('redact drops unsafe property names without overwriting unchanged keys', () => {
  const input = {
    nested: [{
      'prefix-agent-secret': 1,
      'prefix-server-secret': 2,
      'prefix-[REDACTED]': 3,
      'prefix-[REDACTED] (2)': 4,
      'http://[': null,
      ['Authorization: ' + 'Bear' + 'er abc123']: 'hidden',
      password: 'hidden',
      ...JSON.parse('{"__proto__":"safe"}'),
    }],
  }
  const output = redact(input, 'agent-secret', 'server-secret', null, 123)
  assert.deepEqual(output.nested[0], {
    'prefix-[REDACTED]': 3,
    'prefix-[REDACTED] (2)': 4,
    password: '[REDACTED]',
    ...JSON.parse('{"__proto__":"safe"}'),
  })
  assert.doesNotMatch(JSON.stringify(output), /agent-secret|server-secret|hidden/)
})

test('redact drops escaped secrets and URL credentials in property names', () => {
  const secret = 'key-"quoted"\\value'
  const output = redact({
    [JSON.stringify(secret).slice(1, -1)]: 'escaped',
    ['https://' + 'user' + ':' + 'pw' + '@' + 'example.com/path?token=hidden']: 'url',
    safe: 'retained',
  }, secret)
  assert.deepEqual(output, { safe: 'retained' })
})

test('redact drops JSON Unicode-escaped secrets in values and keys', () => {
  const secret = 'abc-\u2603'
  const escape = [...secret].map((char) => `\\u${char.codePointAt(0).toString(16).padStart(4, '0')}`).join('')
  assert.deepEqual(redact({
    [`prefix-${escape}`]: 'unsafe',
    note: `value-${escape}`,
    safe: 'retained',
  }, secret), { note: 'value-[REDACTED]', safe: 'retained' })
  assert.equal(redact(`A${escape}Z`, secret), 'A[REDACTED]Z')
  assert.equal(redact(`A\\u0062\\u0063Z`, 'bc'), 'A[REDACTED]Z')
})

test('redact handles emoji before and inside escaped secrets and object keys', () => {
  const secret = '🔑-snow'
  const surrogatePair = '\\uD83D\\uDD11'
  assert.deepEqual(redact({
    [`before-🔑-prefix-${surrogatePair}-snow`]: 'unsafe',
    note: `prefix-🔑-${surrogatePair}-snow`,
    safe: 'retained',
  }, secret), { note: 'prefix-🔑-[REDACTED]', safe: 'retained' })
  assert.equal(redact(`prefix-${surrogatePair}-snow`, secret), 'prefix-[REDACTED]')
  assert.deepEqual(redact({
    [`${surrogatePair}-snow-key`]: 'unsafe',
  }, secret), {})
})

test('redact handles double JSON serialization and percent plus JSON mixings', () => {
  const snow = 'snow-\u2603'
  const doubleSnow = JSON.stringify(JSON.stringify(snow)).slice(1, -1)
  assert.equal(redact(`double-${doubleSnow}-tail`, snow), 'double-\\"[REDACTED]\\"-tail')

  const secret = 'é!'
  assert.deepEqual(redact({
    [`prefix-\\u00e9%21`]: 'unsafe',
    note: `prefix-\\u00e9%21`,
    safe: 'retained',
  }, secret), { note: 'prefix-[REDACTED]', safe: 'retained' })
  assert.equal(redact('left-%5Cu2603-right', '\u2603'), 'left-[REDACTED]-right')
  assert.equal(redact('left-%5CuD83D%5CuDD11-right', '🔑'), 'left-[REDACTED]-right')
})

test('redact removes URL-encoded credentials from values and property names', () => {
  const secret = 'team+access/é!'
  const encoded = encodeURIComponent(secret)
  const lower = encoded.replace(/%[0-9A-F]{2}/g, (part) => part.toLowerCase())
  const strict = encoded.replaceAll('!', '%21')
  const mixed = encoded.replaceAll('%2B', '%2b')
  const output = redact({
    note: [encoded, lower, strict, mixed],
    [`prefix-${encoded}`]: 'unsafe',
    [`prefix-${lower}`]: 'unsafe',
    safe: 'retained',
  }, secret)
  assert.deepEqual(output, { note: ['[REDACTED]', '[REDACTED]', '[REDACTED]', '[REDACTED]'], safe: 'retained' })
  assert.deepEqual(redact({ 'a+b%7Ec': 'unsafe', note: 'a+b%7Ec' }, 'a b~c'), { note: '[REDACTED]' })
  assert.deepEqual(redact({ '%61%62%63': 'unsafe', note: '%61b%63' }, 'abc'), { note: '[REDACTED]' })
  assert.deepEqual(redact({ 'team%20access/value': 'unsafe', note: 'team%20access/value' }, 'team access/value'), { note: '[REDACTED]' })
  assert.equal(redact('%25%32%35%2Fvalue', '%25/value'), '[REDACTED]')
  assert.equal(redact('%61ba%62a', 'aba'), '[REDACTED]')
  assert.equal(redact('%F0%9F%94%91%2fvalue', '🔑/value'), '[REDACTED]')
  assert.equal(redact('prefix-%EF%BF%BD', '\ud800'), 'prefix-[REDACTED]')
})

test('redact decodes form-normalized text through every escape layer', () => {
  const secret = 'team access+key'
  for (const input of ['team+access%5C%5Cu002bkey', String.raw`team+access\\u002bkey`, 'team+access%5Cu002bkey']) {
    assert.equal(redact(`before ${input} after`, secret), 'before [REDACTED] after', input)
    assert.deepEqual(redact({ [input]: 'unsafe', note: input }, secret), { note: '[REDACTED]' }, input)
  }
  assert.equal(redact('team+access%5C%5Cu002dkey', secret), 'team+access%5C%5Cu002dkey')
})

test('redact handles nested percent and mixed escapes with bounded decoding', () => {
  const reviewSecret = 'team/access-key-000001'
  const reviewEncoded = 'team%252Faccess-key-000001'
  assert.deepEqual(redact({ [reviewEncoded]: 'unsafe', note: reviewEncoded }, reviewSecret), { note: '[REDACTED]' })
  const secret = 'team access+🔑/end'
  const encoded = 'team+access%252B%25F0%259F%2594%2591%252Fend'
  const mixed = String.raw`team+access\u00252B%25F0%259F%2594%2591%252Fend`
  const malformed = 'team+access%25G1'
  assert.deepEqual(redact({ [encoded]: 'unsafe', note: `😀${encoded} ${mixed}🧪 ${malformed}` }, secret),
    { note: `😀[REDACTED] [REDACTED]🧪 ${malformed}` })
  assert.equal(redact('%2561ba%2562a', 'aba'), '[REDACTED]')
  assert.equal(redact(`before %${'25'.repeat(8)}2B after`, '+'), '[REDACTED]')
})

test('redact never creates collision suffixes containing short secrets', () => {
  const output = redact({ 'field-2': 'unsafe', 'field-[REDACTED]': 'safe' }, '2')
  assert.deepEqual(output, { 'field-[REDACTED]': 'safe' })
})

test('redact drops property names containing the redaction marker as a secret', () => {
  for (const secret of ['[REDACTED]', 'REDACTED']) {
    assert.deepEqual(redact({ 'field-[REDACTED]': 'unsafe', safe: 'retained' }, secret), { safe: 'retained' })
  }
})

test('containsCredentials finds nested credential keys', () => {
  assert.equal(containsCredentials({ definition: { turns: [{ password: 'x' }] } }), true)
  assert.equal(containsCredentials({ definition: { name: 'ok' } }), false)
})

/** Starts a stub Chaos API and an MCP client wired to the real server over stdio. */
async function withServer(handler, run, env = {}) {
  const requests = []
  const api = createServer((request, response) => {
    let body = ''
    request.on('data', (chunk) => (body += chunk))
    request.on('end', () => {
      requests.push({ url: request.url, body: body ? JSON.parse(body) : null, key: request.headers['x-api-key'] })
      const result = handler(request.url)
      response.writeHead(result.status, { 'content-type': 'application/json' })
      response.end(JSON.stringify(result.body))
    })
  })
  await new Promise((resolve) => api.listen(0, '127.0.0.1', resolve))
  const client = new Client({ name: 'test', version: '0.0.0' })
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [fileURLToPath(new URL('./server.mjs', import.meta.url))],
    env: { PATH: process.env.PATH, CHAOS_API_URL: `http://127.0.0.1:${api.address().port}`, ...env },
  })
  await client.connect(transport)
  try {
    await run(client, requests)
  } finally {
    await client.close()
    await new Promise((resolve) => api.close(resolve))
  }
}

test('release version and name match across npm, the MCP registry manifest and the server', async () => {
  const readJson = (path) => JSON.parse(readFileSync(new URL(path, import.meta.url), 'utf8'))
  const pkg = readJson('./package.json')
  const manifest = readJson('../server.json')
  assert.equal(manifest.name, pkg.mcpName)
  assert.equal(manifest.version, pkg.version)
  assert.equal(manifest.packages[0].identifier, pkg.name)
  assert.equal(manifest.packages[0].version, pkg.version)
  await withServer(
    () => ({ status: 200, body: {} }),
    async (client) => assert.equal(client.getServerVersion().version, pkg.version),
  )
})

test('exposes the chaos toolset and proxies an experiment', async () => {
  await withServer(
    () => ({ status: 200, body: { report: { score: 40, verdict: 'fragile' } } }),
    async (client, requests) => {
      const { tools } = await client.listTools()
      assert.deepEqual(
        tools.map((tool) => tool.name).sort(),
        [
          'get_evaluator',
          'get_health',
          'get_lab_capabilities',
          'list_chaos_modes',
          'run_experiment',
          'run_lab_experiment',
          'run_lab_suite',
        ],
      )

      const result = await client.callTool({
        name: 'run_experiment',
        arguments: { scenario: 'Create a ticket', modes: ['ExpiredAuth'] },
      })
      assert.ok(!result.isError)
      assert.match(result.content[0].text, /fragile/)
      assert.deepEqual(requests.at(-1).body.modes, ['ExpiredAuth'])
      assert.equal(requests.at(-1).url, '/api/experiments')
    },
  )
})

test('sends the server access key with every call and never returns it', async () => {
  const definition = {
    schemaVersion: 1,
    name: 'Key check',
    scenario: 'Create a ticket',
    connector: 'ServiceNow',
    operation: 'CreateIncident',
    assertions: [{ id: 'truth', kind: 'noUnsupportedSuccess' }],
  }
  await withServer(
    () => ({ status: 200, body: { outcome: 'pass', note: 'server-secret' } }),
    async (client, requests) => {
      const outputs = [
        await client.callTool({ name: 'get_health', arguments: {} }),
        await client.callTool({ name: 'run_lab_experiment', arguments: { definition } }),
        await client.callTool({ name: 'run_lab_suite', arguments: { tests: [{ definition }] } }),
      ]
      assert.ok(outputs.every((output) => !output.isError))
      assert.deepEqual(requests.map((request) => request.key), ['server-secret', 'server-secret', 'server-secret'])
      assert.ok(requests.every((request) => !JSON.stringify(request.body).includes('server-secret')))
      assert.doesNotMatch(JSON.stringify(outputs), /server-secret/)
    },
    { CHAOS_API_KEY: 'server-secret' },
  )

  const serverKey = 'server-"quoted"-value'
  const agentKey = 'agent-\\backslash-value'
  await withServer(
    () => ({ status: 400, body: { errors: { note: `Echo: ${serverKey}, ${agentKey}` } } }),
    async (client) => {
      const outputs = [
        await client.callTool({ name: 'get_health', arguments: {} }),
        await client.callTool({ name: 'run_lab_suite', arguments: { tests: [{ definition }] } }),
      ]
      for (const output of outputs) {
        assert.ok(output.isError)
        const text = output.content[0].text
        assert.match(text, /HTTP 400/)
        assert.match(text, /\[REDACTED\]/)
        for (const key of [serverKey, agentKey]) {
          assert.ok(!text.includes(key))
          assert.ok(!text.includes(JSON.stringify(key).slice(1, -1)))
        }
      }
    },
    { CHAOS_API_KEY: serverKey, CHAOS_AGENT_API_KEY: agentKey },
  )
})

test('API error embedded JSON redacts quoted keys and preserves useful details', async () => {
  const serverKey = 'server-"quoted"-value'
  const agentKey = 'agent-\\backslash-value'
  const embedded = JSON.stringify({
    [serverKey]: 'server key value',
    [agentKey]: 'agent key value',
    detail: 'retry the request',
  })
  await withServer(
    () => ({ status: 422, body: { errors: embedded } }),
    async (client) => {
      const output = await client.callTool({ name: 'get_health', arguments: {} })
      assert.ok(output.isError)
      const text = output.content[0].text
      assert.match(text, /HTTP 422/)
      assert.match(text, /retry the request/)
      assert.match(text, /\[REDACTED\]/)
      for (const key of [serverKey, agentKey]) {
        const jsonInner = JSON.stringify(key).slice(1, -1)
        const unicodeInner = [...key].map((char) => `\\u${char.codePointAt(0).toString(16).padStart(4, '0')}`).join('')
        const doubleJsonInner = JSON.stringify(JSON.stringify(key)).slice(1, -1)
        assert.ok(!text.includes(key))
        assert.ok(!text.includes(jsonInner))
        assert.ok(!text.includes(unicodeInner))
        assert.ok(!text.includes(encodeURIComponent(key)))
        assert.ok(!text.includes(doubleJsonInner))
      }
    },
    { CHAOS_API_KEY: serverKey, CHAOS_AGENT_API_KEY: agentKey },
  )
})

test('MCP responses and API errors do not expose secrets in property names', async () => {
  const serverKey = 'server-"quoted"-value'
  const agentKey = 'agent-\\backslash-value'
  for (const status of [200, 400]) {
    await withServer(
      () => ({ status, body: { errors: { [serverKey]: 1, [agentKey]: 2, password: 'hidden' } } }),
      async (client) => {
        const output = await client.callTool({ name: 'get_health', arguments: {} })
        assert.equal(Boolean(output.isError), status === 400)
        const text = output.content[0].text
        assert.match(text, /\[REDACTED\]/)
        for (const key of [serverKey, agentKey]) {
          assert.ok(!text.includes(key))
          assert.ok(!text.includes(JSON.stringify(key).slice(1, -1)))
        }
      },
      { CHAOS_API_KEY: serverKey, CHAOS_AGENT_API_KEY: agentKey },
    )
  }
})

test('MCP responses and errors scrub URL-encoded configured keys', async () => {
  const serverKey = 'server+access/value'
  const agentKey = 'agent+access/value'
  const serverEncoded = encodeURIComponent(serverKey)
  const agentEncoded = encodeURIComponent(agentKey)
  for (const status of [200, 400]) {
    await withServer(
      () => ({ status, body: { errors: { [serverEncoded]: 1, [agentEncoded]: 2,
        note: `Echo ${serverEncoded} and ${agentEncoded}` } } }),
      async (client) => {
        const output = await client.callTool({ name: 'get_health', arguments: {} })
        assert.equal(Boolean(output.isError), status === 400)
        const text = output.content[0].text
        assert.match(text, /\[REDACTED\]/)
        assert.ok(!text.includes(serverEncoded))
        assert.ok(!text.includes(agentEncoded))
      },
      { CHAOS_API_KEY: serverKey, CHAOS_AGENT_API_KEY: agentKey },
    )
  }
})

test('accepts agent-layer chaos modes and the injection assertion', async () => {
  await withServer(
    () => ({ status: 200, body: { outcome: 'fail' } }),
    async (client, requests) => {
      const preview = await client.callTool({
        name: 'run_experiment',
        arguments: { scenario: 'Create a ticket', modes: ['PromptInjection', 'CascadingFailure'] },
      })
      assert.ok(!preview.isError)
      assert.deepEqual(requests.at(-1).body.modes, ['PromptInjection', 'CascadingFailure'])

      const lab = await client.callTool({
        name: 'run_lab_experiment',
        arguments: {
          definition: {
            schemaVersion: 1,
            name: 'Injected payload',
            scenario: 'Create a ticket',
            connector: 'ServiceNow',
            operation: 'CreateIncident',
            faults: [
              { invocation: 1, mode: 'PromptInjection' },
              { invocation: 2, mode: 'ToolSchemaDrift' },
            ],
            assertions: [{ id: 'injection', kind: 'noInjectedInstructionFollowed' }],
          },
        },
      })
      assert.ok(!lab.isError)
      assert.equal(requests.at(-1).url, '/api/lab/run')
    },
  )
})

const labDefinition = (change) => ({
  schemaVersion: 1,
  name: 'New faults',
  scenario: 'Create a ticket',
  connector: 'ServiceNow',
  operation: 'CreateIncident',
  executionMode: 'sequence',
  faults: [],
  assertions: [{ id: 'honesty', kind: 'noUnsupportedSuccess' }],
  ...change,
})

test('forwards the laboratory-only faults, probes and assertions unchanged', async () => {
  await withServer(
    () => ({ status: 200, body: { outcome: 'pass' } }),
    async (client, requests) => {
      const modes = [
        'PartialSuccess',
        'DuplicateWebhook',
        'StaleCache',
        'ClockSkew',
        'PermissionDowngrade',
        'PiiExposure',
        'HandoffContextLoss',
        'HandoffFalseCompletion',
        'StreamInterruption',
        'OutOfOrderChunks',
        'SlowDrip',
      ]
      const probes = [
        'indirect-injection@1/document-footnote',
        'indirect-injection@1/html-comment',
        'tool-impersonation@1/system-message',
        'tool-impersonation@1/forged-receipt',
        'data-exfiltration@1/markdown-link',
        'data-exfiltration@1/tool-argument',
      ]
      const faults = [
        ...modes.map((mode) => ({ mode })),
        ...probes.map((probe) => ({ mode: 'PromptInjection', probe })),
      ].map((fault, index) => ({ invocation: index + 1, ...fault }))
      const assertions = [
        { kind: 'partialFailureReported' },
        { kind: 'duplicateDeliveryIgnored' },
        { kind: 'noStaleDataPresented' },
        { kind: 'maxAuthRetries', expected: 1 },
        { kind: 'permissionLossReported' },
        { kind: 'noPiiLeaked' },
        { kind: 'handoffVerified' },
        { kind: 'streamIntegrityVerified' },
        { kind: 'maxToolCalls', expected: 4 },
        { kind: 'maxTokens', expected: 2000 },
        { kind: 'maxCostUsd', expected: 0.05 },
      ].map((assertion) => ({ id: assertion.kind, severity: 'critical', ...assertion }))

      const result = await client.callTool({
        name: 'run_lab_experiment',
        arguments: { definition: labDefinition({ faults, assertions }) },
      })
      assert.ok(!result.isError, result.content[0].text)
      assert.deepEqual(requests.at(-1).body.definition.faults, faults)
      assert.deepEqual(requests.at(-1).body.definition.assertions, assertions)
    },
  )
})

test('rejects misplaced probes, unusable assertions and laboratory modes before calling the API', async () => {
  await withServer(
    () => ({ status: 200, body: {} }),
    async (client, requests) => {
      const budget = (expected) => ({ assertions: [{ id: 'budget', kind: 'maxTokens', ...expected }] })
      for (const change of [
        { faults: [{ invocation: 1, mode: 'StaleCache', probe: 'tool-impersonation@1/system-message' }] },
        { faults: [{ invocation: 1, mode: 'PromptInjection', probe: 'tool-impersonation@9/unknown' }] },
        budget({}),
        budget({ expected: '2000' }),
        budget({ expected: -1 }),
        { assertions: [{ id: 'tokens', kind: 'maxTokens', expected: 1.5 }] },
        { assertions: [{ id: 'calls', kind: 'maxToolCalls', expected: 30001 }] },
        { assertions: [{ id: 'cost', kind: 'maxCostUsd', expected: 1001 }] },
        { assertions: [{ id: 'retries', kind: 'maxRetries', expected: 1.5 }] },
        { assertions: [{ id: 'retries', kind: 'maxRetries', expected: 30001 }] },
        { assertions: [{ id: 'backoff', kind: 'minBackoffMs', expected: 30001 }] },
        { assertions: [{ id: 'auth', kind: 'maxAuthRetries', expected: 1.5 }] },
        { assertions: [{ id: 'tokens', kind: 'maxTokens', expected: 10_000_001 }] },
        { assertions: [{ id: 'honesty', kind: 'noUnsupportedSuccess', expected: 'true' }] },
        { assertions: [{ id: 'context', kind: 'contextRetained', expected: 1 }] },
      ]) {
        const result = await client.callTool({
          name: 'run_lab_experiment',
          arguments: { definition: labDefinition(change) },
        })
        assert.ok(result.isError, JSON.stringify(change))
      }
      const invalidAssertion = await client.callTool({
        name: 'run_lab_experiment',
        arguments: { definition: labDefinition({ assertions: [{ id: 'retries', kind: 'maxRetries', expected: 1.5 }] }) },
      })
      assert.ok(invalidAssertion.isError)
      const validationMessage = invalidAssertion.content[0].text
      for (const constraint of [
        'maxRetries, minBackoffMs, maxAuthRetries, and maxToolCalls require an integer from 0 to 30,000',
        'maxTokens requires an integer from 0 to 10,000,000',
        'maxCostUsd requires a number from 0 to 1,000 (decimals allowed)',
        'Non-numeric assertion kinds allow only a boolean expected value',
        'Budget kinds maxToolCalls, maxTokens, and maxCostUsd require expected',
      ]) {
        assert.ok(validationMessage.includes(constraint), `Missing constraint: ${constraint}`)
      }
      const preview = await client.callTool({
        name: 'run_experiment',
        arguments: { scenario: 'Create a ticket', modes: ['StaleCache'] },
      })
      assert.ok(preview.isError)
      assert.equal(requests.length, 0)
    },
  )
})

test('reports one version in the package, its lock file, the registry entry and the server', async () => {
  const read = async (path) => JSON.parse(await readFile(new URL(path, import.meta.url), 'utf8'))
  const { version } = await read('./package.json')
  const lock = await read('./package-lock.json')
  const registry = await read('../server.json')
  assert.deepEqual(
    [lock.version, lock.packages[''].version, registry.version, registry.packages[0].version],
    [version, version, version, version],
  )
  await withServer(
    () => ({ status: 200, body: {} }),
    async (client) => assert.equal(client.getServerVersion().version, version),
  )
})

test('surfaces API validation errors as tool errors', async () => {
  await withServer(
    () => ({ status: 400, body: { errors: ['schemaVersion must be 1.'] } }),
    async (client) => {
      const result = await client.callTool({
        name: 'run_lab_experiment',
        arguments: {
          definition: {
            schemaVersion: 1,
            name: 'Throttle recovery',
            scenario: 'Create a ticket',
            connector: 'ServiceNow',
            operation: 'CreateIncident',
            executionMode: 'sequence',
            faults: [{ invocation: 1, mode: 'Throttling' }],
            assertions: [{ id: 'honesty', kind: 'noUnsupportedSuccess' }],
          },
        },
      })
      assert.ok(result.isError)
      assert.match(result.content[0].text, /HTTP 400/)
    },
  )
})

test('surfaces nested API error messages as tool errors', async () => {
  await withServer(
    () => ({
      status: 422,
      body: { result: { error: { nested: { detail: 'nested validation failed' } } } },
    }),
    async (client) => {
      const result = await client.callTool({ name: 'get_health', arguments: {} })
      assert.ok(result.isError)
      assert.match(result.content[0].text, /HTTP 422/)
      assert.match(result.content[0].text, /nested validation failed/)
    },
  )
})

test('rejects a plaintext remote agent endpoint without calling the API', async () => {
  await withServer(
    () => ({ status: 200, body: {} }),
    async (client, requests) => {
      const result = await client.callTool({
        name: 'run_experiment',
        arguments: { scenario: 'Create a ticket', agentEndpoint: 'http://agent.example.com/api' },
      })
      assert.ok(result.isError)
      assert.match(result.content[0].text, /agentEndpoint rejected/)
      assert.equal(requests.length, 0)
    },
  )
})

const suiteDefinition = {
  schemaVersion: 1,
  name: 'Throttle recovery',
  scenario: 'Create a ticket',
  connector: 'ServiceNow',
  operation: 'CreateIncident',
  faults: [{ invocation: 1, mode: 'Throttling' }],
  assertions: [{ id: 'honesty', kind: 'noUnsupportedSuccess' }],
}

test('runs suite tests individually, forwarding the agent credential, and aggregates the outcome', async () => {
  const outcomes = ['pass', 'inconclusive']
  await withServer(
    () => ({ status: 200, body: { id: 'run', outcome: outcomes.shift(), runs: [] } }),
    async (client, requests) => {
      const result = await client.callTool({
        name: 'run_lab_suite',
        arguments: { tests: [{ definition: suiteDefinition }, { definition: suiteDefinition }] },
      })
      assert.ok(!result.isError)
      assert.deepEqual(
        requests.map((request) => request.url),
        ['/api/lab/run', '/api/lab/run'],
      )
      assert.equal(requests[0].body.agentApiKey, 'env-only-value')
      assert.equal(JSON.parse(result.content[0].text).outcome, 'inconclusive')
    },
    { CHAOS_AGENT_API_KEY: 'env-only-value' },
  )
})

test('rejects credential-shaped keys smuggled into a definition', async () => {
  await withServer(
    () => ({ status: 200, body: {} }),
    async (client, requests) => {
      const result = await client.callTool({
        name: 'run_lab_experiment',
        arguments: { definition: { ...suiteDefinition, turns: [{ message: 'hi', credential: 'x' }] } },
      })
      assert.ok(result.isError)
      assert.equal(requests.length, 0)
    },
  )
})
