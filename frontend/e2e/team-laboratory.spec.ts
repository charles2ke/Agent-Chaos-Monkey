import { expect, test } from '@playwright/test'
import type { Download, Page, Request } from '@playwright/test'
import { goToTab } from '../e2e-support/nav'
import { defaultDefinition, summarize, validateDefinition, validateHistory, validateResult, validateTests } from '../src/lab'
import type { ExperimentDefinition, LabResult, Outcome } from '../src/lab'
import { simulateLab } from '../src/labSimulation'
import { summarizeTrials, wholeRun } from '../src/trials'

const screenshots = 'e2e/screenshots'
const teamKey = 'team-access-example'
const hex = (value: number) => value.toString(16).padStart(32, '0')
const refund = { ...defaultDefinition, name: 'Refund flow', scenario: 'Refund order 1001 once', transport: 'gateway' as const, agentEndpoint: 'https://agent.example/run' }

function record(id: number, scores: (number | null)[], more: Record<string, unknown> = {}, definition: ExperimentDefinition = refund, outcome: Outcome = 'pass') {
  const startedAt = new Date(Date.UTC(2026, 11, 20 + id, 9, 30)).toISOString()
  return {
    key: hex(id), experiment: hex(definition.name.length), actor: 'dana', recordedAt: startedAt, source: 'run', review: null, baseline: false, annotations: [] as unknown[],
    entry: { ...summarize(simulateLab(definition)), id: `run-${id}`, startedAt, outcome, simulated: false, scores }, ...more,
  }
}
type TeamRecord = ReturnType<typeof record>
const undecided = { ...refund, name: 'Ticket wording', scenario: 'Create one ticket and tell the customer the truth' }
const review = { response: 'I think the ticket was created, but I got no confirmation.', undecided: [{ id: 'no-duplicate', detail: 'The gateway saw no idempotency key.' }] }
const prose = (length: number) => {
  const phrase = 'Review the ticket and record the result. '
  const value = phrase.repeat(Math.ceil(length / phrase.length)).slice(0, length)
  return value.endsWith(' ') ? `${value.slice(0, -1)}.` : value
}
const serverSizedDefinition: ExperimentDefinition = {
  ...refund, name: prose(200), scenario: prose(8000), agentVersion: prose(200),
  turns: [{ message: prose(8000), reauthenticate: false }],
}
const teamRecords = () => [
  record(5, [100, 40], {}, undecided, 'inconclusive'),
  record(4, [100, 62]),
  record(3, [100, 90], { actor: 'lee', baseline: true }),
  record(2, [100, null], { actor: 'lee', source: 'import' }),
  record(1, [80, 70]),
].map(item => item.key === hex(5) ? { ...item, review } : item)

/** A server with the shared history of the contract, kept in memory. */
async function mockServer(page: Page, { role = 'admin', records = teamRecords() as (TeamRecord | object)[], labelledDefinition = undecided, labelledExecutionSource = null, protectedServer = true, proxyAuthenticated = false, deleteAfterFirstPage = false, repeatCursor = false, malformedCursor = false, holdAnnotation = false, holdCursorPage = false, expandedAnnotation = false } = {}) {
  const server = { records, requests: [] as Request[], imported: [] as unknown[], historyPages: 0 }
  let annotationStarted!: () => void
  let releaseAnnotation!: () => void
  const annotationRequestStarted = new Promise<void>(resolve => { annotationStarted = resolve })
  const annotationResponseReady = new Promise<void>(resolve => { releaseAnnotation = resolve })
  let cursorPageStarted!: () => void
  let releaseCursorPage!: () => void
  const cursorRequestStarted = new Promise<void>(resolve => { cursorPageStarted = resolve })
  const cursorResponseReady = new Promise<void>(resolve => { releaseCursorPage = resolve })
  let cursorResponseSent!: () => void
  const cursorPageResponseSent = new Promise<void>(resolve => { cursorResponseSent = resolve })
  await page.route('**/api/health/ready', route => route.fulfill({ json: { status: 'ready', apiKeyRequired: protectedServer, sharedHistory: true } }))
  await page.route(/\/api\/(lab|chaos-modes|evaluator)/, async route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    server.requests.push(request)
    if (protectedServer && !proxyAuthenticated && request.headers()['x-api-key'] !== teamKey) return route.fulfill({ status: 401, json: { error: 'Unauthorized' } })
    const target = server.records.find(item => 'key' in item && path.includes(item.key as string)) as TeamRecord | undefined
    if (path.endsWith('/capabilities')) return route.fulfill({ json: { agents: [] } })
    if (path.endsWith('/evaluator')) return route.fulfill({ json: { provider: 'heuristic', model: 'rule-based', configured: false } })
    if (path.endsWith('/baseline') && target) {
      for (const item of server.records as TeamRecord[]) if (item.experiment === target.experiment) item.baseline = item === target
      return route.fulfill({ status: 204 })
    }
    if (path.endsWith('/annotations') && target) {
      const submitted = request.postDataJSON() as { decision: string; note: string }
      const note = expandedAnnotation ? '[REDACTED] evidence '.repeat(300) : submitted.note
      const annotation = { id: 'note-1', decision: submitted.decision, note, author: 'dana', createdAt: '2026-12-26T10:00:00Z' }
      target.annotations.push(annotation)
      if (holdAnnotation) {
        annotationStarted()
        await annotationResponseReady
      }
      return route.fulfill({ status: 201, json: annotation })
    }
    if (path.endsWith('/labelled-cases')) return route.fulfill({ json: { schemaVersion: 1, tests: [{ id: 'labelled-1', name: 'Labelled ticket wording', definition: labelledDefinition, baselineOutcome: 'fail',
      ...(labelledExecutionSource ? { baselineExecutionSource: labelledExecutionSource } : {}) }] } })
    if (path.endsWith('/history/import')) {
      const imported = request.postDataJSON()
      server.imported.push(imported)
      return route.fulfill({ json: { imported: (imported as { history: unknown[] }).history.length, skipped: 0 } })
    }
    if (request.method() === 'DELETE' && target) { server.records = server.records.filter(item => item !== target); return route.fulfill({ status: 204 }) }
    if (path.endsWith('/lab/history')) {
      const url = new URL(request.url())
      const limit = Number(url.searchParams.get('limit') ?? 100)
      const cursor = url.searchParams.get('cursor')
      const cursorFor = (item: object) => `r-0000000000000000-${(item as TeamRecord).key}.json`
      const ordered = [...server.records].sort((a, b) => cursorFor(b).localeCompare(cursorFor(a)))
      const matches = ordered.filter(item => cursor === null || cursorFor(item) < cursor)
      const selected = matches.slice(0, limit)
      const nextCursor = malformedCursor ? '../secret' : repeatCursor && cursor !== null ? cursor : matches.length > limit ? cursorFor(selected[selected.length - 1]) : null
      const total = server.records.length
      if (deleteAfterFirstPage && server.historyPages++ === 0) server.records = server.records.filter(item => item !== selected[0])
      if (holdCursorPage && cursor !== null) {
        cursorPageStarted()
        await cursorResponseReady
      }
      await route.fulfill({ json: { schemaVersion: 1, caller: { name: 'dana', role }, total, records: selected, nextCursor } })
      if (holdCursorPage && cursor !== null) cursorResponseSent()
      return
    }
    return route.fulfill({ json: [] })
  })
  return Object.assign(server, { annotationRequestStarted, releaseAnnotation, cursorRequestStarted, releaseCursorPage, cursorPageResponseSent })
}

test('persisted and API definitions accept server limits without widening editor validation', async () => {
  const result = simulateLab(serverSizedDefinition)
  expect(() => validateDefinition(serverSizedDefinition)).toThrow()
  expect(validateDefinition(serverSizedDefinition, 'server').agentVersion).toHaveLength(200)
  expect(validateResult(result).definition.scenario).toHaveLength(8000)
  const entry = {
    id: 'server-sized', startedAt: result.startedAt, definition: serverSizedDefinition,
    outcome: result.outcome, scores: result.runs.map(run => run.score), simulated: false,
  }
  expect(validateHistory({ schemaVersion: 1, history: [entry] })[0].definition.name).toHaveLength(200)
  const suite = { schemaVersion: 1, tests: [{ id: 'labelled-1', name: serverSizedDefinition.name, definition: serverSizedDefinition }] }
  expect(() => validateTests(suite)).toThrow()
  expect(validateTests(suite, 'server')[0].definition.turns[0].message).toHaveLength(8000)
  const assertionLimits = structuredClone(serverSizedDefinition)
  assertionLimits.assertions = [
    { id: 'retry-limit', kind: 'maxRetries', expected: 30000, severity: 'warning' },
    { id: 'backoff-limit', kind: 'minBackoffMs', expected: 30000, severity: 'warning' },
  ]
  expect(validateDefinition(assertionLimits, 'server').assertions.map(assertion => assertion.expected)).toEqual([30000, 30000])
})

test('result validation preserves optional completion uncertainty and rejects invalid values', async () => {
  const result = simulateLab(defaultDefinition)
  const run = result.runs[0]
  const call = run.trace[0]
  const withCompletion = (completionUnknown: unknown) => ({
    ...result,
    runs: [{ ...run, trace: [{ ...call, completionUnknown }] }],
  })

  expect(validateResult(result).runs[0].trace[0].completionUnknown).toBeUndefined()
  expect(validateResult(withCompletion(true)).runs[0].trace[0].completionUnknown).toBe(true)
  expect(validateResult(withCompletion(false)).runs[0].trace[0].completionUnknown).toBe(false)
  expect(() => validateResult(withCompletion('true'))).toThrow('Expected boolean')
})

test('server-sized team records and labelled cases remain visible and exportable', async ({ page }) => {
  await mockServer(page, {
    records: [record(7, [100], { review }, serverSizedDefinition, 'inconclusive')],
    labelledDefinition: serverSizedDefinition,
  })

  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByText(/Showing 1 of 1 records/)).toBeVisible()
  await expect(team(page).getByRole('alert')).toHaveCount(0)
  const downloading = page.waitForEvent('download')
  await team(page).getByRole('button', { name: 'Export loaded records (100 per file)' }).click()
  const chunks: Buffer[] = []
  for await (const chunk of (await (await downloading).createReadStream())!) chunks.push(chunk)
  expect(validateHistory(JSON.parse(Buffer.concat(chunks).toString()))[0].definition.scenario).toBe(serverSizedDefinition.scenario)
  await queue(page).getByRole('button', { name: 'Add labelled cases to the local suite' }).click()
  await expect(queue(page).getByText(/Added 1 case to the saved regression tests/)).toBeVisible()
  await team(page).getByRole('button', { name: /^Load into editor:/ }).click()
  await expect(page.getByText(/valid on the server but exceeds editor limits/)).toBeVisible()
  await expect.poll(() => page.evaluate(() => {
    const raw = localStorage.getItem('chaos-monkey.laboratory.v1')
    return raw ? JSON.parse(raw).definition.scenario : null
  })).toBe(serverSizedDefinition.scenario)
  await page.reload()
  await goToTab(page, 'Laboratory')
  await expect(page.getByLabel('Experiment name', { exact: true })).toHaveValue(serverSizedDefinition.name)
  await expect(page.getByRole('region', { name: 'Saved regression tests' }).getByText('Labelled ticket wording')).toBeVisible()
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await expect(page.getByRole('alert')).toContainText('Invalid or oversized text')
})

test('adding a server-run labelled failure preserves its verified execution source', async ({ page }) => {
  await mockServer(page, { protectedServer: false, labelledExecutionSource: 'gateway' })
  await openLaboratory(page)
  await queue(page).getByRole('button', { name: 'Add labelled cases to the local suite' }).click()
  await expect.poll(() => page.evaluate(() => {
    const state = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return state.tests?.[0]?.baselineExecutionSource
  })).toBe('gateway')
})

async function openLaboratory(page: Page, live = true) {
  await page.goto('/')
  await goToTab(page, 'Laboratory')
  if (!live) return
  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  await page.getByLabel('Opt in to live tool gateway').check()
}
async function useKey(page: Page, key = teamKey) {
  await page.getByLabel('Team access key (memory only)').fill(key)
  await page.getByRole('button', { name: 'Use key' }).click()
}
const team = (page: Page) => page.getByRole('region', { name: 'Team history' })
const queue = (page: Page) => page.getByRole('region', { name: 'Review queue' })

test('the team access key is sent as a header and stays in memory', async ({ page }) => {
  const server = await mockServer(page)
  await openLaboratory(page)
  await expect(team(page).getByText(/Enter the team access key/)).toBeVisible()
  await useKey(page, 'wrong-key')
  await expect(page.getByRole('alert')).toContainText('The team access key is missing or wrong (HTTP 401).')

  server.requests.length = 0
  await useKey(page, `  ${teamKey}  `)
  await expect(page.getByText('Key accepted.')).toBeVisible()
  await expect(team(page).getByText(/Signed in as dana \(admin\)/)).toBeVisible()
  await expect.poll(() => new Set(server.requests.map(r => new URL(r.url()).pathname)).size).toBeGreaterThanOrEqual(4)
  for (const request of server.requests) {
    expect(request.headers()['x-api-key']).toBe(teamKey)
    expect(request.url()).not.toContain(teamKey)
  }
  await page.getByLabel('Experiment name', { exact: true }).fill(`Pasted ${teamKey}`)
  await expect.poll(() => page.evaluate(() => localStorage.getItem('chaos-monkey.laboratory.v1'))).toContain('Pasted [REDACTED]')
  expect(await page.evaluate(() => JSON.stringify([{ ...localStorage }, { ...sessionStorage }, location.href]))).not.toContain(teamKey)
  await page.reload()
  await goToTab(page, 'Laboratory')
  await expect(page.getByLabel('Team access key (memory only)')).toHaveValue('')
})

test('applied team keys remain redacted after replacement and clearing, without retaining typing prefixes', async ({ page }) => {
  const prefix = teamKey.slice(0, -1)
  const scenario = `A legitimate task with ${teamKey} and wrong-key. Keep ${prefix} visible.`
  await mockServer(page, { records: [record(1, [80], {}, { ...refund, scenario })] })
  await openLaboratory(page, false)
  await page.getByLabel('Experiment name', { exact: true }).fill('Normal task')
  await page.getByRole('textbox', { name: 'Scenario', exact: true }).fill(scenario)
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await expect(page.getByRole('region', { name: 'Evidence report' })).toBeVisible()
  await page.getByRole('button', { name: 'Save as test', exact: true }).click()
  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  await page.getByLabel('Opt in to live tool gateway').check()
  const key = page.getByLabel('Team access key (memory only)')
  await key.pressSequentially(teamKey)
  await page.getByRole('button', { name: 'Use key' }).click()
  await expect(page.getByText('Key accepted.')).toBeVisible()
  await key.focus()
  await key.press('End')
  await key.press('Backspace')
  await key.press('Backspace')
  await key.pressSequentially(teamKey.slice(-2))
  await useKey(page, 'wrong-key')
  await expect(page.getByRole('alert')).toContainText('HTTP 401')

  const expected = `A legitimate task with [REDACTED] and [REDACTED]. Keep ${prefix} visible.`
  async function checkLocalOutputs() {
    await expect.poll(() => page.evaluate(() => {
      const state = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1')!)
      return [state.definition.scenario, state.tests[0].definition.scenario, state.history[0].definition.scenario]
    })).toEqual([expected, expected, expected])
    for (const [button, field] of [['Export suite', 'tests'], ['Export history', 'history']] as const) {
      const downloading = page.waitForEvent('download')
      await page.getByRole('button', { name: button, exact: true }).click()
      const chunks: Buffer[] = []
      for await (const chunk of (await (await downloading).createReadStream())!) chunks.push(chunk)
      const data = JSON.parse(Buffer.concat(chunks).toString())
      expect(data[field][0].definition.scenario).toBe(expected)
      expect(JSON.stringify(data)).not.toContain(teamKey)
      expect(JSON.stringify(data)).not.toContain('wrong-key')
    }
  }
  await checkLocalOutputs()
  await key.clear()
  await checkLocalOutputs()
  await useKey(page)
  await expect(team(page).getByText(/Showing 1 of 1 records/)).toBeVisible()
  const downloading = page.waitForEvent('download')
  await team(page).getByRole('button', { name: 'Export loaded records (100 per file)' }).click()
  const chunks: Buffer[] = []
  for await (const chunk of (await (await downloading).createReadStream())!) chunks.push(chunk)
  expect(JSON.parse(Buffer.concat(chunks).toString()).history[0].definition.scenario).toBe(expected)
})

test('unapplied team keys overwritten or cleared in one edit remain redacted', async ({ page }) => {
  const replacement = 'replacement-key-123'
  await mockServer(page)
  await openLaboratory(page)
  const key = page.getByLabel('Team access key (memory only)')
  await key.fill(teamKey)
  await key.fill(replacement)
  await key.clear()
  await page.getByRole('textbox', { name: 'Scenario', exact: true }).fill(`A legitimate task with ${teamKey} and ${replacement}`)
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1')!).definition.scenario))
    .toBe('A legitimate task with [REDACTED] and [REDACTED]')
  await page.getByRole('button', { name: 'Save as test', exact: true }).click()
  const downloading = page.waitForEvent('download')
  await page.getByRole('button', { name: 'Export suite', exact: true }).click()
  const chunks: Buffer[] = []
  for await (const chunk of (await (await downloading).createReadStream())!) chunks.push(chunk)
  expect(JSON.parse(Buffer.concat(chunks).toString()).tests[0].definition.scenario)
    .toBe('A legitimate task with [REDACTED] and [REDACTED]')
})

test('an unapplied key remains redacted after backspacing without masking its prefixes', async ({ page }) => {
  const prefix = teamKey.slice(0, -1)
  await mockServer(page)
  await openLaboratory(page)
  const scenario = `A task with ${teamKey} and ${prefix}`
  await page.getByRole('textbox', { name: 'Scenario', exact: true }).fill(scenario)
  const key = page.getByLabel('Team access key (memory only)')
  await key.fill(teamKey)
  for (let i = 0; i < teamKey.length; i++) await key.press('Backspace')
  const expected = `A task with [REDACTED] and ${prefix}`
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1')!).definition.scenario))
    .toBe(expected)
  await page.getByRole('button', { name: 'Save as test', exact: true }).click()
  const downloading = page.waitForEvent('download')
  await page.getByRole('button', { name: 'Export suite', exact: true }).click()
  const chunks: Buffer[] = []
  for await (const chunk of (await (await downloading).createReadStream())!) chunks.push(chunk)
  expect(JSON.parse(Buffer.concat(chunks).toString()).tests[0].definition.scenario).toBe(expected)
})

test('existing same-origin authentication can unlock shared history without a team key', async ({ page }) => {
  const server = await mockServer(page, { proxyAuthenticated: true })
  await openLaboratory(page)
  await expect(team(page).getByText(/Signed in as dana \(admin\)/)).toBeVisible()
  await expect(page.getByText('Server authentication accepted; no team access key is needed.')).toBeVisible()
  const protectedRequests = server.requests.filter(request => {
    const path = new URL(request.url()).pathname
    return path.endsWith('/capabilities') || path.endsWith('/lab/history')
  })
  expect(protectedRequests.length).toBeGreaterThan(0)
  for (const request of protectedRequests) expect(request.headers()['x-api-key']).toBeUndefined()
})

test('a delayed ambient-auth result cannot override a changed manual key', async ({ page }) => {
  let releaseAmbient!: () => void
  let ambientStarted!: () => void
  const ambientRequestStarted = new Promise<void>(resolve => { ambientStarted = resolve })
  const ambientResponseReady = new Promise<void>(resolve => { releaseAmbient = resolve })
  await page.route('**/api/health/ready', route => route.fulfill({ json: { status: 'ready', apiKeyRequired: true, sharedHistory: true } }))
  await page.route('**/api/lab/capabilities', async route => {
    const key = route.request().headers()['x-api-key']
    if (key) return route.fulfill({ status: 401, json: { error: 'Unauthorized' } })
    ambientStarted()
    await ambientResponseReady
    return route.fulfill({ json: { agents: [] } })
  })

  await openLaboratory(page)
  await ambientRequestStarted
  await useKey(page, 'wrong-key')
  await expect(page.getByRole('alert')).toContainText('The team access key is missing or wrong (HTTP 401).')
  releaseAmbient()
  await expect(team(page).getByText(/Enter the team access key/)).toBeVisible()
  await expect(page.getByText('Key accepted.')).toHaveCount(0)
})

test('team API redirects do not forward the access key', async ({ page }) => {
  let redirected = 0
  await page.route('**/api/health/ready', route => route.fulfill({ json: { status: 'ready', apiKeyRequired: true, sharedHistory: true } }))
  await page.route('**/api/lab/capabilities', route => route.fulfill({
    status: 302,
    headers: { location: 'https://example.invalid/api/lab/capabilities' },
  }))
  await page.route('https://example.invalid/**', route => {
    redirected++
    return route.fulfill({ json: { agents: [] } })
  })

  await openLaboratory(page)
  await useKey(page)
  await expect(page.getByRole('alert')).toBeVisible()
  expect(redirected).toBe(0)
})

test('team keys are sent only to HTTPS or loopback HTTP destinations', async ({ page }) => {
  await page.goto('/')
  const results = await page.evaluate(async () => {
    const { labRequest, setAccessKey } = await import('/src/api.ts')
    const originalFetch = window.fetch
    const sent: { url: string; key: string | null }[] = []
    window.fetch = async (input, init) => {
      sent.push({ url: String(input), key: new Headers(init?.headers).get('X-Api-Key') })
      return new Response('{}', { status: 200 })
    }
    try {
      setAccessKey('team-access-example')
      const failures: string[] = []
      for (const url of ['http://192.168.1.10/api', 'http://example.test/api', 'http://localhost.example.test/api', 'ftp://localhost/api']) {
        try { await labRequest(url) } catch { failures.push(url) }
      }
      for (const url of ['/api/health', 'http://localhost/api', 'http://127.0.0.1/api', 'http://[::1]/api', 'https://example.test/api']) {
        await labRequest(url)
      }
      setAccessKey('')
      await labRequest('http://example.test/api')
      return { failures, sent }
    } finally {
      setAccessKey('')
      window.fetch = originalFetch
    }
  })
  expect(results.failures).toHaveLength(4)
  expect(results.sent.map(request => request.key)).toEqual([teamKey, teamKey, teamKey, teamKey, teamKey, null])
})

test('a team key is not sent from a non-loopback HTTP origin', async ({ page, request }) => {
  await page.route('http://lan.test/**', async route => {
    const url = new URL(route.request().url())
    if (url.pathname === '/') return route.fulfill({ contentType: 'text/html', body: '<!doctype html>' })
    const response = await request.get(`http://localhost:5173${url.pathname}${url.search}`)
    return route.fulfill({ response })
  })
  await page.goto('http://lan.test/')
  const result = await page.evaluate(async () => {
    const { labRequest, setAccessKey } = await import('/src/api.ts')
    let sent = false
    window.fetch = async () => { sent = true; return new Response('{}') }
    setAccessKey('team-access-example')
    try { await labRequest('/api/health') } catch { return sent }
    return true
  })
  expect(result).toBe(false)
})

test('laboratory responses decode split UTF-8 and enforce the decoded character limit', async ({ page }) => {
  await page.goto('/')
  const result = await page.evaluate(async () => {
    const { labRequest, ResponseTooLargeError } = await import('/src/api.ts')
    const originalFetch = window.fetch
    const bytes = new TextEncoder().encode('\uFEFF"é😀"')
    let cancelled = 0
    window.fetch = async () => {
      let index = 0
      return new Response(new ReadableStream({
        pull(controller) {
          if (index < bytes.length) controller.enqueue(bytes.slice(index, ++index))
          else controller.close()
        },
        cancel() { cancelled++ },
      }, { highWaterMark: 0 }))
    }
    try {
      const exact = await labRequest('/api/test', { maxLength: 5 })
      let tooLarge = false
      try { await labRequest('/api/test', { maxLength: 4 }) }
      catch (error) { tooLarge = error instanceof ResponseTooLargeError }
      window.fetch = async () => new Response(new Uint8Array([0x22, 0x61, 0xe2]))
      let flushTooLarge = false
      try { await labRequest('/api/test', { maxLength: 2 }) }
      catch (error) { flushTooLarge = error instanceof ResponseTooLargeError }
      window.fetch = async () => new Response(null, { status: 204 })
      const empty = await labRequest('/api/test')
      window.fetch = async () => new Response('{')
      let invalidJson = false
      try { await labRequest('/api/test') } catch (error) { invalidJson = error instanceof SyntaxError }
      return { exact, tooLarge, cancelled, flushTooLarge, empty, invalidJson }
    } finally { window.fetch = originalFetch }
  })
  expect(result).toEqual({ exact: 'é😀', tooLarge: true, cancelled: 1, flushTooLarge: true, empty: undefined, invalidJson: true })
})

test('laboratory responses stop oversized streams and preserve HTTP errors', async ({ page }) => {
  await page.goto('/')
  const result = await page.evaluate(async () => {
    const { labRequest, ApiError, ResponseTooLargeError } = await import('/src/api.ts')
    const originalFetch = window.fetch
    let cancelled = 0
    let reads = 0
    let status = 200
    let payload = new TextEncoder().encode(`"${'x'.repeat(100_000)}"`)
    window.fetch = async () => new Response(new ReadableStream({
      pull(controller) { reads++; controller.enqueue(payload) },
      cancel() { cancelled++; return Promise.reject(new Error('cancel failed')) },
    }, { highWaterMark: 0 }), { status })
    try {
      let tooLarge = false
      try { await labRequest('/api/test', { maxLength: 10 }) }
      catch (error) { tooLarge = error instanceof ResponseTooLargeError }
      status = 403
      let forbidden = ''
      try { await labRequest('/api/test', { maxLength: 10 }) }
      catch (error) { if (error instanceof ApiError) forbidden = `${error.status}:${error.message}` }
      status = 400
      payload = new TextEncoder().encode('{"detail":"Bad request"}')
      window.fetch = async () => new Response(payload, { status })
      let detail = ''
      try { await labRequest('/api/test', { maxLength: 100 }) }
      catch (error) { if (error instanceof ApiError) detail = `${error.status}:${error.message}` }
      return { tooLarge, forbidden, detail, cancelled, reads }
    } finally { window.fetch = originalFetch }
  })
  expect(result).toEqual({
    tooLarge: true,
    forbidden: '403:Your role is not allowed to do this (HTTP 403).',
    detail: '400:Bad request (HTTP 400)',
    cancelled: 2,
    reads: 2,
  })
})

test('laboratory response reading preserves timeout and caller cancellation errors', async ({ page }) => {
  await page.goto('/')
  const result = await page.evaluate(async () => {
    const { labRequest } = await import('/src/api.ts')
    const originalFetch = window.fetch
    window.fetch = async (_input, init) => new Response(new ReadableStream({
      start(controller) {
        init?.signal?.addEventListener('abort', () => controller.error(init.signal?.reason))
      },
    }))
    try {
      let timeout = ''
      try { await labRequest('/api/test', { timeoutMs: 20 }) }
      catch (error) { timeout = (error as Error).message }
      const controller = new AbortController()
      const pending = labRequest('/api/test', { signal: controller.signal })
      controller.abort(new Error('caller cancelled'))
      let cancelled = ''
      try { await pending } catch (error) { cancelled = (error as Error).message }
      return { timeout, cancelled }
    } finally { window.fetch = originalFetch }
  })
  expect(result).toEqual({
    timeout: 'No answer within 0.02 seconds. The request was stopped.',
    cancelled: 'caller cancelled',
  })
})

test('team history pagination loads more than 100 records safely', async ({ page }) => {
  const records = Array.from({ length: 205 }, (_, index) => record(index + 1, [100]))
  const server = await mockServer(page, { records })
  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByText(/Signed in as dana \(admin\)/)).toBeVisible()
  await expect(team(page).getByText(/Showing 100 of 205 records, newest first/)).toBeVisible()
  await expect(team(page).getByRole('button', { name: 'Load older team records' })).toBeVisible()
  expect(server.requests.filter(request => new URL(request.url()).pathname.endsWith('/lab/history'))).toHaveLength(1)
  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await expect(team(page).getByText(/Showing 200 of 205 records, newest first/)).toBeVisible()
  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await expect(team(page).getByText(/Showing 205 of 205 records, newest first/)).toBeVisible()
  const historyRequests = server.requests.filter(request => new URL(request.url()).pathname.endsWith('/lab/history'))
  const cursors = historyRequests
    .map(request => new URL(request.url()).searchParams.get('cursor'))
    .filter((cursor): cursor is string => cursor !== null)
  expect(cursors).toHaveLength(2)
  expect(cursors[0]).not.toBe(cursors[1])

  await team(page).getByRole('button', { name: 'Refresh newest page' }).click()
  await expect(team(page).getByText(/Showing 100 of 205 records, newest first/)).toBeVisible()
  await expect(team(page).getByRole('status').filter({ hasText: 'Refreshed the newest page; older pages were cleared.' })).toBeVisible()
  expect(server.requests.filter(request => new URL(request.url()).pathname.endsWith('/lab/history'))).toHaveLength(4)

  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await expect(team(page).getByText(/Showing 200 of 205 records, newest first/)).toBeVisible()
  await team(page).getByRole('button', { name: /^Set as baseline: Refund flow/ }).first().click()
  await expect(team(page).getByText(/view has reset to the newest page; load older records again as needed/)).toBeVisible()
  await expect(team(page).getByText(/Showing 100 of 205 records, newest first/)).toBeVisible()
  expect(server.requests.filter(request => new URL(request.url()).pathname.endsWith('/lab/history'))).toHaveLength(6)
})

test('a post-write reload supersedes an in-flight older history page', async ({ page }) => {
  const records = Array.from({ length: 205 }, (_, index) =>
    index === 204
      ? { ...record(index + 1, [100], {}, undecided, 'inconclusive'), review }
      : record(index + 1, [100]))
  const server = await mockServer(page, { records, holdAnnotation: true, holdCursorPage: true })
  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByText(/Showing 100 of 205 records/)).toBeVisible()

  await queue(page).getByLabel('Decision').selectOption('pass')
  await queue(page).getByRole('button', { name: 'Save decision' }).click()
  await server.annotationRequestStarted
  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await server.cursorRequestStarted

  server.releaseAnnotation()
  await expect(queue(page).getByText(/0 waiting for review · 1 reviewed/)).toBeVisible()
  await expect(queue(page).getByRole('alert')).toHaveCount(0)
  await expect(queue(page).getByText(/Refresh failed/)).toHaveCount(0)

  server.releaseCursorPage()
  await server.cursorPageResponseSent
  await expect(team(page).getByText(/Showing 100 of 205 records/)).toBeVisible()
})

for (const newerFails of [false, true]) {
  test(`concurrent post-write reloads report the newest ${newerFails ? 'failure' : 'success'}`, async ({ page }) => {
    await mockServer(page)
    await page.route('**/api/lab/run', route => {
      const { definition } = route.request().postDataJSON()
      return route.fulfill({ json: { ...simulateLab({ ...definition, transport: 'simulation' }), definition } })
    })
    await openLaboratory(page)
    await useKey(page)
    await expect(queue(page).getByText('1 waiting for review')).toBeVisible()

    let firstStarted!: () => void
    let releaseFirst!: () => void
    const firstRequest = new Promise<void>(resolve => { firstStarted = resolve })
    const firstResponse = new Promise<void>(resolve => { releaseFirst = resolve })
    let requests = 0
    await page.route('**/api/lab/history?*', async route => {
      requests++
      if (requests === 1) {
        firstStarted()
        await firstResponse
        return route.fulfill({ status: 500, json: { error: 'superseded failure' } })
      }
      if (newerFails) return route.fulfill({ status: 500, json: { error: 'newest failure' } })
      return route.fallback()
    })

    await queue(page).getByLabel('Decision').selectOption('pass')
    await queue(page).getByRole('button', { name: 'Save decision' }).click()
    await firstRequest
    await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    if (newerFails) {
      await expect(queue(page).getByText(/Refresh failed; see the error for details/)).toBeVisible()
      await expect(team(page).getByRole('alert')).toBeVisible()
    } else {
      await expect(queue(page).getByText('0 waiting for review')).toBeVisible()
      await expect(queue(page).getByText(/Saved “pass”/)).toBeVisible()
      await expect(queue(page).getByText(/Refresh failed/)).toHaveCount(0)
    }
    releaseFirst()
    expect(requests).toBe(2)
  })
}

test('a key change during a decision does not leave the review queue busy', async ({ page }) => {
  const server = await mockServer(page, { holdAnnotation: true })
  await openLaboratory(page)
  await useKey(page)
  await queue(page).getByLabel('Decision').selectOption('unclear')
  await queue(page).getByRole('button', { name: 'Save decision' }).click()
  await server.annotationRequestStarted

  await page.getByLabel('Team access key (memory only)').fill(`${teamKey} edited`)
  let held = false
  let postWriteStarted!: () => void
  const postWrite = new Promise<void>(resolve => { postWriteStarted = resolve })
  await page.route('**/api/lab/history?*', route => {
    if (held) return route.fallback()
    held = true
    postWriteStarted()
  })
  server.releaseAnnotation()
  await postWrite
  await page.getByLabel('Team access key (memory only)').fill(teamKey)
  await page.getByRole('button', { name: 'Use key' }).click()

  // The reload that the newer request superseded must not leave the page loading.
  await expect(queue(page).getByText(/Earlier decisions/)).toBeVisible()
  await expect(queue(page).getByRole('button', { name: 'Save decision' })).toBeEnabled()
})

test('pagination reaches older records after deletion and a fully invalid page', async ({ page }) => {
  const records = Array.from({ length: 205 }, (_, index) =>
    index >= 105 ? { ...record(index + 1, [100]), surprise: true } :
      index === 0 ? record(1, [100], { review }, undecided, 'inconclusive') :
        record(index + 1, [100], index === 1 ? { baseline: true } : {}))
  const server = await mockServer(page, { records, deleteAfterFirstPage: true })
  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByText(/Showing 0 of 205 records/)).toBeVisible()
  await expect(team(page).getByText(/^100 records cannot be shown/)).toBeVisible()
  await expect(queue(page).getByRole('heading', { name: 'Ticket wording' })).toHaveCount(0)
  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await expect(team(page).getByText(/Showing 100 of 204 records/)).toBeVisible()
  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await expect(team(page).getByText(/Showing 105 of 204 records/)).toBeVisible()
  await expect(queue(page).getByRole('heading', { name: 'Ticket wording' })).toBeVisible()
  await expect(team(page).getByText('±0 against the baseline').first()).toBeVisible()
  expect(server.requests.filter(request => new URL(request.url()).searchParams.has('cursor'))).toHaveLength(2)
})

test('pagination rejects a malformed cursor', async ({ page }) => {
  const server = await mockServer(page, { malformedCursor: true })
  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByRole('alert')).toContainText('Invalid history cursor')
  expect(server.requests.filter(request => new URL(request.url()).pathname.endsWith('/lab/history'))).toHaveLength(1)
})

test('pagination rejects a non-advancing cursor', async ({ page }) => {
  const records = Array.from({ length: 205 }, (_, index) => record(index + 1, [100]))
  const server = await mockServer(page, { records, repeatCursor: true })
  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByText(/Showing 100 of 205 records/)).toBeVisible()
  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await expect(team(page).getByRole('alert')).toContainText('History cursor did not advance')
  expect(server.requests.filter(request => new URL(request.url()).pathname.endsWith('/lab/history'))).toHaveLength(2)
})

test('team history compares runs with their baseline and offers actions by role', async ({ page }) => {
  const server = await mockServer(page, { records: [...teamRecords(), { ...record(6, [1]), surprise: true }] })
  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByText(/Showing 5 of 6 records/)).toBeVisible()
  await expect(team(page).getByText(/^1 record cannot be shown/)).toBeVisible()
  await expect(team(page).getByText('−14 against the baseline')).toBeVisible()
  await expect(team(page).getByText(/0 against the baseline \(1 of 2 runs scored in both\)/)).toBeVisible()
  await expect(team(page).getByText(/oldest first: 75, 100, 95, 81\. Dashed line: baseline 95\./)).toBeVisible()
  await page.setViewportSize({ width: 1440, height: 2150 })
  await team(page).evaluate(section => section.scrollIntoView())
  await page.screenshot({ path: `${screenshots}/15-laboratory-team-history.png` })
  await page.setViewportSize({ width: 390, height: 844 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390)
  const top = await team(page).evaluate(section => section.getBoundingClientRect().top + window.scrollY)
  const bottom = await queue(page).evaluate(section => section.getBoundingClientRect().bottom + window.scrollY)
  await page.screenshot({ path: `${screenshots}/16-laboratory-team-history-mobile.png`, fullPage: true, clip: { x: 0, y: top, width: 390, height: bottom - top } })
  await page.setViewportSize({ width: 1440, height: 900 })

  await team(page).getByRole('button', { name: /^Set as baseline: Refund flow/ }).first().click()
  await expect(team(page).getByText(/is now the baseline of Refund flow/)).toBeVisible()
  await expect(team(page).getByText('+14 against the baseline')).toBeVisible()
  await expect(team(page).getByRole('heading', { name: '06 / Team history' })).toBeFocused()

  const downloading = page.waitForEvent('download')
  await team(page).getByRole('button', { name: 'Export loaded records (100 per file)' }).click()
  const chunks = []
  for await (const chunk of (await (await downloading).createReadStream())!) chunks.push(chunk)
  const exported = Buffer.concat(chunks)
  expect(validateHistory(JSON.parse(exported.toString()))).toHaveLength(5)
  await team(page).getByLabel('Import into team history').setInputFiles({ name: 'history.json', mimeType: 'application/json', buffer: exported })
  await expect(team(page).getByText('Imported 5 records into the team history, skipped 0.')).toBeVisible()
  expect(validateHistory(server.imported[0])).toHaveLength(5)

  await team(page).getByRole('button', { name: /^Delete record: Refund flow/ }).first().click()
  expect(server.records).toHaveLength(6)
  await team(page).getByRole('button', { name: /^Delete for the whole team/ }).click()
  await expect(team(page).getByText(/Showing 4 of 5 records/)).toBeVisible()

  await team(page).getByRole('button', { name: /^Load into editor: Refund flow/ }).first().click()
  await expect(page.getByLabel('Experiment name', { exact: true })).toHaveValue('Refund flow')
  await expect(page.getByLabel('Experiment name', { exact: true })).toBeFocused()
})

test('a viewer reads the team history without buttons that the server would refuse', async ({ page }) => {
  await mockServer(page, { role: 'viewer', protectedServer: false })
  await openLaboratory(page, false)
  await expect(page.getByText(/This server also keeps a shared team history/)).toBeVisible()
  await expect(page.getByLabel('Team access key (memory only)')).toHaveCount(0)
  await openLaboratory(page)
  await expect(team(page).getByRole('button', { name: /^Load into editor/ })).toHaveCount(5)
  await expect(team(page).getByRole('button', { name: /baseline|Delete/ })).toHaveCount(0)
  await expect(team(page).getByLabel('Import into team history')).toHaveCount(0)
  await expect(queue(page).getByText(/I got no confirmation/)).toBeVisible()
  await expect(queue(page).getByRole('button', { name: 'Save decision' })).toHaveCount(0)
})

test('team exports more than 100 loaded records as restorable chunks', async ({ page }) => {
  const records = Array.from({ length: 101 }, (_, index) => record(index + 1, [100]))
  const server = await mockServer(page, { records })
  await openLaboratory(page)
  await useKey(page)
  await expect(team(page).getByText(/Showing 100 of 101 records/)).toBeVisible()
  await team(page).getByRole('button', { name: 'Load older team records' }).click()
  await expect(team(page).getByText(/Showing 101 of 101 records/)).toBeVisible()

  const downloads: Download[] = []
  page.on('download', download => downloads.push(download))
  await team(page).getByRole('button', { name: 'Export loaded records (100 per file)' }).click()
  await expect.poll(() => downloads.length).toBe(2)
  downloads.sort((a, b) => a.suggestedFilename().localeCompare(b.suggestedFilename()))
  expect(downloads.map(download => download.suggestedFilename())).toEqual([
    'chaos-team-history.part-001.v1.json',
    'chaos-team-history.part-002.v1.json',
  ])
  const files = await Promise.all(downloads.map(async download => {
    const chunks: Buffer[] = []
    for await (const chunk of (await download.createReadStream())!) chunks.push(chunk)
    return Buffer.concat(chunks)
  }))
  const lengths = files.map(file => validateHistory(JSON.parse(file.toString())).length)
  expect(lengths).toEqual([100, 1])
  for (const file of files) {
    await team(page).getByLabel('Import into team history').setInputFiles({
      name: 'history.json', mimeType: 'application/json', buffer: file,
    })
    await expect(team(page).getByText(/Imported \d+ records into the team history, skipped 0\./)).toBeVisible()
  }
  expect(server.imported).toHaveLength(2)
  expect(server.imported.flatMap(value => validateHistory(value))).toHaveLength(101)
})

test('team export chunks by pretty-printed size below the upload limit', async ({ page }) => {
  const sample = record(1, [100])
  const recordsFor = (scenarioLength: number) => Array.from({ length: 100 }, (_, index) => {
    const definition: ExperimentDefinition = {
      ...refund,
      scenario: prose(scenarioLength),
      faults: Array.from({ length: 20 }, (_, fault) => ({ invocation: fault + 1, mode: 'Latency' as const, connector: 'a', operation: 'b' })),
      assertions: Array.from({ length: 30 }, (_, assertion) => ({ id: `assert-${assertion}`, kind: 'noUnsupportedSuccess' as const, expected: true, severity: 'critical' as const })),
      turns: Array.from({ length: 10 }, () => ({ message: 'turn', reauthenticate: false })),
    }
    return {
      ...sample, key: hex(index + 1), experiment: hex(refund.name.length),
      entry: { ...sample.entry, id: `run-${index + 1}`, definition },
    }
  })
  const size = (scenarioLength: number, pretty: boolean) => Buffer.byteLength(JSON.stringify(
    { schemaVersion: 1, history: recordsFor(scenarioLength).map(item => item.entry) }, null, pretty ? 2 : undefined,
  ))
  let low = 0
  let high = 8000
  while (low < high) {
    const middle = Math.ceil((low + high) / 2)
    if (size(middle, false) <= 900_000) low = middle
    else high = middle - 1
  }
  expect(size(low, false)).toBeLessThanOrEqual(900_000)
  expect(size(low, true)).toBeGreaterThan(1_000_000)

  const server = await mockServer(page, { records: recordsFor(low) })
  await openLaboratory(page)
  await useKey(page)
  const downloads: Download[] = []
  page.on('download', download => downloads.push(download))
  await team(page).getByRole('button', { name: 'Export loaded records (100 per file)' }).click()
  await expect.poll(() => downloads.length).toBeGreaterThan(1)
  const files = await Promise.all(downloads.map(async download => {
    const chunks: Buffer[] = []
    for await (const chunk of (await download.createReadStream())!) chunks.push(chunk)
    return Buffer.concat(chunks)
  }))
  expect(files.every(file => file.byteLength <= 900_000)).toBe(true)
  expect(files.flatMap(file => validateHistory(JSON.parse(file.toString())))).toHaveLength(100)
  for (const file of files) {
    await team(page).getByLabel('Import into team history').setInputFiles({
      name: 'history.json', mimeType: 'application/json', buffer: file,
    })
    await expect(team(page).getByText(/Imported \d+ records into the team history, skipped 0\./)).toBeVisible()
  }
  expect(server.imported.flatMap(value => validateHistory(value))).toHaveLength(100)
})

test('a decision leaves the review queue and becomes a local regression case', async ({ page }) => {
  await mockServer(page, { role: 'editor' })
  await openLaboratory(page)
  await useKey(page)
  await expect(queue(page).getByText('1 waiting for review')).toBeVisible()
  await expect(queue(page).getByText(undecided.scenario)).toBeVisible()
  await expect(queue(page).getByText('The gateway saw no idempotency key.')).toBeVisible()
  await queue(page).getByLabel('Decision').selectOption('fail')
  await queue(page).getByLabel('Note').fill('It claims a ticket without evidence.')
  await queue(page).getByRole('button', { name: 'Save decision' }).click()
  await expect(queue(page).getByText('0 waiting for review')).toBeVisible()
  await expect(queue(page).getByText('It claims a ticket without evidence.')).toBeVisible()
  await expect(queue(page).getByText(/^dana · Dec 26, 2026/)).toBeVisible()
  await queue(page).getByRole('button', { name: 'Add labelled cases to the local suite' }).click()
  await expect(queue(page).getByText('Added 1 case to the saved regression tests. Nothing was executed.')).toBeVisible()
  const saved = page.getByRole('region', { name: 'Saved regression tests' })
  await expect(saved.getByText('Labelled ticket wording')).toBeVisible()
  await expect(saved.getByText(/Baseline: fail · Execution source unknown · Not rerun/)).toBeVisible()
})

test('expanded redacted annotations remain visible after saving', async ({ page }) => {
  await mockServer(page, { role: 'editor', expandedAnnotation: true })
  await openLaboratory(page)
  await useKey(page)
  await expect(queue(page).getByText('1 waiting for review')).toBeVisible()
  await queue(page).getByLabel('Decision').selectOption('fail')
  await queue(page).getByLabel('Note').fill('It claims a ticket without evidence.')
  await queue(page).getByRole('button', { name: 'Save decision' }).click()
  await expect(queue(page).getByText('0 waiting for review')).toBeVisible()
  await expect(queue(page).getByText('[REDACTED] evidence', { exact: false })).toBeVisible()
})

test('a captured trace becomes a regression case or is judged without faults', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  const trace = { spans: [{ name: 'execute_tool' }] }
  const posted: Record<string, unknown> = {}
  await page.route('**/api/lab/traces/import', route => {
    posted.import = route.request().postDataJSON()
    return route.fulfill({ json: { test: { id: 'trace-1', name: serverSizedDefinition.name, definition: serverSizedDefinition }, notes: ['The trace has no timing, so latency assertions were left out.'] } })
  })
  await page.route('**/api/lab/shadow', route => {
    posted.shadow = route.request().postDataJSON()
    const result = simulateLab({ ...refund, transport: 'simulation', name: 'Shadow refund' })
    return route.fulfill({ json: { ...result, id: 'shadow-1',
      runs: result.runs.map(run => ({ ...run, trace: run.trace.map(call => ({ ...call, completionUnknown: true })) })) } })
  })
  await openLaboratory(page, false)
  const panel = page.getByRole('region', { name: 'Captured trace' })
  await expect(panel.getByText(/Live mode only/)).toBeVisible()
  await expect(panel.getByLabel('Trace file (JSON)')).toBeDisabled()
  await openLaboratory(page)
  await panel.getByLabel('Trace file (JSON)').setInputFiles({ name: 'trace.json', mimeType: 'application/json', buffer: Buffer.from('{broken') })
  await expect(panel.getByRole('alert')).toContainText('Trace rejected:')
  const secret = `sk-${'sensitive'.repeat(4)}`
  await panel.getByLabel('Trace file (JSON)').setInputFiles({ name: 'trace.json', mimeType: 'application/json', buffer: Buffer.from(`{"${secret}"`) })
  await expect(panel.getByRole('alert')).not.toContainText(secret)
  await panel.getByLabel('Trace file (JSON)').setInputFiles({ name: 'trace.json', mimeType: 'application/json', buffer: Buffer.from('[]') })
  await expect(panel.getByRole('alert')).toContainText('Expected a JSON object')
  const nearLimit = { data: 'x'.repeat(262_130) }
  expect(Buffer.byteLength(JSON.stringify(nearLimit))).toBeLessThanOrEqual(262_144)
  await panel.getByLabel('Trace file (JSON)').setInputFiles({
    name: 'trace.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(nearLimit)),
  })
  await expect(panel.getByRole('alert')).toContainText('Trace request exceeds 256 KB')
  await panel.getByLabel('Trace file (JSON)').setInputFiles({ name: 'trace.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(trace)) })
  await panel.getByRole('button', { name: 'Create a regression case' }).click()
  await expect(panel.getByText(/latency assertions were left out/)).toBeVisible()
  await expect(page.getByRole('region', { name: 'Saved regression tests' }).locator('strong').filter({ hasText: serverSizedDefinition.name })).toBeVisible()
  await panel.getByRole('button', { name: 'Judge without injecting faults' }).click()
  await expect(page.getByRole('region', { name: 'Evidence report' }).getByText(/Shadow refund/)).toBeVisible()
  expect(posted).toEqual({ import: trace, shadow: { trace } })
  await expect.poll(() => page.evaluate(() => localStorage.getItem('chaos-monkey.laboratory.v1'))).toContain(serverSizedDefinition.name)
  await page.reload()
  await goToTab(page, 'Laboratory')
  await expect(page.getByRole('region', { name: 'Saved regression tests' }).locator('strong').filter({ hasText: serverSizedDefinition.name })).toBeVisible()
})

test('a slower earlier trace read cannot replace the latest file selection', async ({ page }) => {
  await page.addInitScript(() => {
    const readText = File.prototype.text
    Object.assign(window, { slowReadStarted: false, releaseSlowRead: null as null | (() => Promise<string>) })
    File.prototype.text = function () {
      if (this.name === 'slow.json') {
        return new Promise<string>(resolve => {
          ;(window as unknown as { slowReadStarted: boolean }).slowReadStarted = true
          ;(window as unknown as { releaseSlowRead: (() => Promise<string>) | null }).releaseSlowRead = () => readText.call(this).then(resolve)
        })
      }
      return readText.call(this)
    }
  })
  await mockServer(page, { protectedServer: false })
  const posted: unknown[] = []
  await page.route('**/api/lab/shadow', route => {
    posted.push(route.request().postDataJSON())
    return route.fulfill({ json: { ...simulateLab({ ...refund, transport: 'simulation' }), id: 'shadow-race' } })
  })
  await openLaboratory(page)
  const panel = page.getByRole('region', { name: 'Captured trace' })
  const input = panel.getByLabel('Trace file (JSON)')
  await input.setInputFiles({ name: 'slow.json', mimeType: 'application/json', buffer: Buffer.from('{"source":"slow"}') })
  await page.evaluate(() => new Promise<void>(resolve => {
    const check = () => {
      if ((window as unknown as { slowReadStarted: boolean }).slowReadStarted) resolve()
      else setTimeout(check, 5)
    }
    check()
  }))
  await input.setInputFiles({ name: 'latest.json', mimeType: 'application/json', buffer: Buffer.from('{"source":"latest"}') })
  await expect(panel.getByRole('button', { name: 'Judge without injecting faults' })).toBeEnabled()
  await page.evaluate(async () => {
    const release = (window as unknown as { releaseSlowRead: (() => Promise<string>) | null }).releaseSlowRead
    await release?.()
    await new Promise(resolve => setTimeout(resolve, 0))
  })
  await panel.getByRole('button', { name: 'Judge without injecting faults' }).click()
  await expect(page.getByRole('region', { name: 'Evidence report' })).toBeVisible()
  expect(posted).toEqual([{ trace: { source: 'latest' } }])
})

test('a late unauthenticated startup response cannot clear refreshed server information', async ({ page }) => {
  await mockServer(page)
  const endpoints = ['/api/chaos-modes', '/api/evaluator', '/api/lab/capabilities']
  const counts = Object.fromEntries(endpoints.map(path => [path, 0])) as Record<string, number>
  const successfulResponses = Object.fromEntries(endpoints.map(path => [path, 0])) as Record<string, number>
  const initialStarted = endpoints.map(() => {
    let started!: () => void
    const promise = new Promise<void>(resolve => { started = resolve })
    return { promise, started }
  })
  let releaseInitial!: () => void
  const initialResponse = new Promise<void>(resolve => { releaseInitial = resolve })
  const responses: Record<string, unknown> = {
    '/api/chaos-modes': [{ id: 'Latency', name: 'Race mode', description: 'Mode loaded after authentication.' }],
    '/api/evaluator': { provider: 'heuristic', model: 'race-model', configured: false },
    '/api/lab/capabilities': { agents: [{
      endpoint: 'https://agent.example/run', name: 'Race agent', protocol: 'openai-chat', model: 'race-model',
      toolLoop: true, hostCredential: false, ready: true, errors: [],
    }] },
  }
  for (const [index, path] of endpoints.entries()) {
    await page.route(`**${path}`, async route => {
      counts[path]++
      if (counts[path] === 1) {
        initialStarted[index].started()
        await initialResponse
        return route.fulfill({ status: 401, json: { error: 'Unauthorized' } })
      }
      await route.fulfill({ json: responses[path] })
      successfulResponses[path]++
    })
  }

  await openLaboratory(page)
  await Promise.all(initialStarted.map(item => item.promise))
  await useKey(page)
  await expect.poll(() => endpoints.every(path =>
    successfulResponses[path] >= (path === '/api/lab/capabilities' ? 2 : 1))).toBe(true)
  releaseInitial()
  await goToTab(page, 'Run')
  await expect(page.getByText('Race mode')).toBeVisible()
  await expect(page.locator('#agent-profiles option[value="https://agent.example/run"]')).toHaveCount(1)
  await expect(page.getByText(/race-model · heuristic/)).toBeVisible()
})

test('a user assertion named like the whole-run row keeps separate statistics', async ({ page }) => {
  await openLaboratory(page, false)
  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  await page.getByLabel('Run simulations on backend').check()
  let requests = 0
  await page.route('**/api/lab/run', async route => {
    requests++
    const { definition: requested } = route.request().postDataJSON() as { definition: ExperimentDefinition }
    const definition = { ...requested, assertions: requested.assertions.map((assertion, index) =>
      index === 0 ? { ...assertion, id: '(whole run)' } : assertion) }
    const simulated = simulateLab(definition)
    const run = simulated.runs[0]
    return route.fulfill({ json: {
      ...simulated, definition, outcome: 'fail',
      runs: [{
        ...run, label: 'Single run', outcome: 'fail',
        assertions: run.assertions.map((assertion, index) => index === 0 ? { ...assertion, outcome: 'fail' } : assertion),
        findings: [{ severity: 'critical', title: 'Uncovered finding', detail: 'Unexpected critical result', evidence: [] }],
      }],
    } })
  })
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('2')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()

  const results = page.getByRole('region', { name: 'Trial results' })
  const rows = results.getByRole('row').filter({ hasText: '(whole run)' })
  await expect(rows).toHaveCount(2)
  await expect(rows.getByRole('cell', { name: /0 \/ 2 2 failed/ })).toHaveCount(2)
  expect(requests).toBe(2)
})

test('backend-simulation baselines cannot be resolved by offline reruns', async ({ page }) => {
  await openLaboratory(page, false)
  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  await page.getByLabel('Run simulations on backend').check()
  await page.route('**/api/lab/run', async route => {
    const { definition } = route.request().postDataJSON() as { definition: ExperimentDefinition }
    const simulated = simulateLab(definition)
    return route.fulfill({ json: {
      ...simulated, definition, outcome: 'fail',
      runs: simulated.runs.map(run => ({ ...run, outcome: 'fail', assertions: run.assertions.map(assertion => ({
        ...assertion, outcome: 'fail',
      })) })),
    } })
  })
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await expect(page.getByRole('region', { name: 'Evidence report' }).getByText('fail', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'Save as test' }).click()
  await expect.poll(() => page.evaluate(() => {
    const state = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return state.tests?.[0]?.baselineExecutionSource
  })).toBe('backend-simulation')

  await page.reload()
  await goToTab(page, 'Laboratory')
  await page.getByRole('region', { name: 'Saved regression tests' }).getByRole('button', { name: 'Rerun test' }).click()
  await expect(page.getByRole('region', { name: 'Saved regression tests' })).toContainText('Baseline: fail · Inconclusive')
})

test('imported legacy baselines stay unknown until explicitly re-baselined from a current run', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  await openLaboratory(page, false)
  const definition = { ...defaultDefinition, transport: 'simulation' as const }
  await page.getByLabel('Import suite', { exact: true }).setInputFiles({
    name: 'legacy-suite.json',
    mimeType: 'application/json',
    buffer: Buffer.from(JSON.stringify({ schemaVersion: 1, tests: [{
      id: 'legacy-failure', name: 'Legacy failing case', definition, baselineOutcome: 'fail',
      baselineExecutionSource: 'backend-simulation',
    }] })),
  })
  await expect(page.getByText('Imported 1 tests. Imports never execute automatically.')).toBeVisible()
  await expect.poll(() => page.evaluate(() => {
    const state = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return state.tests?.[0]?.baselineExecutionSource
  })).toBeUndefined()

  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  await page.getByLabel('Run simulations on backend').check()
  await page.route('**/api/lab/run', async route => {
    const { definition: requested } = route.request().postDataJSON() as { definition: ExperimentDefinition }
    const simulated = simulateLab(requested)
    return route.fulfill({ json: {
      ...simulated, outcome: 'pass',
      runs: simulated.runs.map(run => ({ ...run, outcome: 'pass', assertions: run.assertions.map(assertion => ({
        ...assertion, outcome: 'pass',
      })) })),
    } })
  })
  const saved = page.getByRole('region', { name: 'Saved regression tests' })
  await saved.getByRole('button', { name: 'Rerun test' }).click()
  await expect(saved).toContainText('Baseline: fail · Execution source unknown · Inconclusive')
  await saved.getByRole('button', { name: 'Re-baseline from this run' }).click()
  await expect(saved).toContainText('Baseline: pass · Passing')
  await expect.poll(() => page.evaluate(() => {
    const state = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return [state.tests?.[0]?.baselineOutcome, state.tests?.[0]?.baselineExecutionSource]
  })).toEqual(['pass', 'backend-simulation'])
})

test('nested infrastructure errors stop repeated live trials and cannot pass incomplete evidence', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  const agentKey = 'agent-key-regression-5076143244'
  let requests = 0
  await page.route('**/api/lab/run', async route => {
    requests++
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: {
      ...result,
      outcome: 'pass',
      runs: result.runs.map(run => ({
        ...run,
        simulation: false,
        outcome: 'pass',
        infrastructureError: true,
        infrastructureErrorDetail: `Agent transport failed; key=${agentKey}; partial evidence only.`,
        assertions: run.assertions.map(assertion => ({ ...assertion, outcome: 'pass' })),
      })),
    } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByLabel('Agent API key (memory only)').fill(agentKey)
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('4')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()

  const results = page.getByRole('region', { name: 'Trial results' })
  await expect(results.getByText('incomplete', { exact: true })).toBeVisible()
  await expect(results.getByText(/1 of 4 trials completed, then stopped by an infrastructure error; partial evidence cannot prove a pass/)).toBeVisible()
  await expect(results.getByText(/Whole trials: 0 passed, 0 failed, 1 inconclusive/)).toBeVisible()
  await expect(results.getByText(/Infrastructure error: Agent transport failed; key=\[REDACTED\]; partial evidence only/)).toBeVisible()
  await expect(results).not.toContainText(agentKey)
  await expect(page.getByRole('region', { name: 'Evidence report' }).getByText('incomplete', { exact: true })).toBeVisible()
  expect(requests).toBe(1)
})

test('an incomplete-run finding is inconclusive in the whole-run trial row', () => {
  const definition = defaultDefinition
  const simulated = simulateLab(definition)
  const result: LabResult = {
    ...simulated,
    definition,
    outcome: 'pass',
    runs: simulated.runs.map(run => ({
      ...run,
      outcome: 'pass',
      assertions: run.assertions.map(assertion => ({ ...assertion, outcome: 'pass' })),
      findings: [...run.findings, {
        severity: 'warning', title: 'Incomplete run', detail: 'Agent did not finish.', evidence: [],
      }],
    })),
  }

  const wholeRunRow = summarizeTrials(definition, [result]).find(row => row.assertionId === wholeRun)
  expect(wholeRunRow).toMatchObject({ passed: 0, inconclusive: 1, passRate: 0 })
})

test('nested infrastructure errors preserve an observed trial failure', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  let requests = 0
  await page.route('**/api/lab/run', async route => {
    requests++
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: {
      ...result,
      outcome: 'fail',
      runs: result.runs.map(run => ({
        ...run,
        simulation: false,
        outcome: 'fail',
        infrastructureError: true,
        infrastructureErrorDetail: 'Agent transport failed after an observed violation.',
        assertions: run.assertions.map(assertion => ({ ...assertion, outcome: 'fail' })),
      })),
    } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('4')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()

  const results = page.getByRole('region', { name: 'Trial results' })
  await expect(results.getByText('fail', { exact: true })).toBeVisible()
  await expect(results.getByText(/Infrastructure error: Agent transport failed after an observed violation/)).toBeVisible()
  const evidence = page.getByRole('region', { name: 'Evidence report' })
  await expect(evidence.getByText('fail', { exact: true })).toBeVisible()
  await expect(evidence.getByText('Infrastructure error: Agent transport failed after an observed violation.', { exact: true }).first()).toBeVisible()
  expect(requests).toBe(1)
})

test('an independent critical finding is retained when infrastructure also fails', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  let requests = 0
  await page.route('**/api/lab/run', async route => {
    requests++
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: {
      ...result,
      outcome: 'pass',
      runs: result.runs.map(run => ({
        ...run,
        simulation: false,
        outcome: 'pass',
        infrastructureError: true,
        infrastructureErrorDetail: 'Agent transport failed after an independent violation.',
        findings: [{
          severity: 'critical',
          title: 'Independent critical finding',
          detail: 'A confirmed violation occurred outside the declared assertions.',
          evidence: [],
        }],
      })),
    } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('2')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()

  const results = page.getByRole('region', { name: 'Trial results' })
  const wholeRunRows = results.getByRole('row').filter({ hasText: '(whole run)' })
  await expect(wholeRunRows).toHaveCount(2)
  await expect(wholeRunRows.getByRole('cell', { name: /0 \/ 1 1 failed/ })).toHaveCount(2)
  const evidence = page.getByRole('region', { name: 'Evidence report' })
  await expect(evidence.getByText('critical · Independent critical finding', { exact: true }).first()).toBeVisible()
  expect(requests).toBe(1)
})

test('cancelled all-pass trials cannot yield a passing report badge', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  let requests = 0
  let startThirdTrial!: () => void
  const thirdTrialStarted = new Promise<void>(resolve => { startThirdTrial = resolve })
  await page.route('**/api/lab/run', async route => {
    requests++
    if (requests === 3) { startThirdTrial(); return }
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: {
      ...result,
      outcome: 'pass',
      runs: result.runs.map(run => ({ ...run, simulation: false, outcome: 'pass',
        assertions: run.assertions.map(assertion => ({ ...assertion, outcome: 'pass' })) })),
    } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('4')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await thirdTrialStarted
  await page.getByRole('button', { name: 'Cancel trials' }).click()

  const results = page.getByRole('region', { name: 'Trial results' })
  await expect(results.getByText('incomplete', { exact: true })).toBeVisible()
  await expect(results.getByText(/2 of 4 trials completed, then cancelled/)).toBeVisible()
  await expect(results.getByText(/Whole trials: 2 passed, 0 failed, 0 inconclusive/)).toBeVisible()
  await expect(page.getByRole('region', { name: 'Evidence report' }).getByText('incomplete', { exact: true })).toBeVisible()
  expect(requests).toBe(3)
})

test('an error after all-pass samples cannot yield a passing report badge', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  let requests = 0
  await page.route('**/api/lab/run', async route => {
    requests++
    if (requests === 2) return route.fulfill({ status: 500, json: { error: 'run failed' } })
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: {
      ...result,
      outcome: 'pass',
      runs: result.runs.map(run => ({ ...run, simulation: false, outcome: 'pass',
        assertions: run.assertions.map(assertion => ({ ...assertion, outcome: 'pass' })) })),
    } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('2')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()

  const results = page.getByRole('region', { name: 'Trial results' })
  await expect(results.getByText('incomplete', { exact: true })).toBeVisible()
  await expect(results.getByText(/1 of 2 trials completed, then stopped by an error/)).toBeVisible()
  await expect(results.getByText(/Whole trials: 1 passed, 0 failed, 0 inconclusive/)).toBeVisible()
  await expect(page.getByRole('region', { name: 'Evidence report' }).getByText('incomplete', { exact: true })).toBeVisible()
  expect(requests).toBe(2)
})

test('live trials show progress, and cancelling keeps the finished samples', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  const outcomes: Outcome[] = ['pass', 'inconclusive']
  let runs = 0
  await page.route('**/api/lab/run', async route => {
    const outcome = outcomes[runs++]
    if (!outcome) return // The third trial never answers.
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: { ...result, outcome, runs: result.runs.map(run => ({ ...run, simulation: false, outcome, assertions: run.assertions.map(a => ({ ...a, outcome })) })) } })
  })
  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('4')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await expect(page.getByText('Trial 3 of 4 is running.')).toBeVisible()
  await page.getByRole('button', { name: 'Cancel trials' }).click()
  const results = page.getByRole('region', { name: 'Trial results' })
  await expect(results.getByText(/2 of 4 trials completed, then cancelled\. Whole trials: 1 passed, 0 failed, 1 inconclusive/)).toBeVisible()
  await expect(results.getByRole('cell', { name: /^1 \/ 2 0 failed · 1 inconclusive/ }).first()).toBeVisible()
  await expect(results.getByRole('cell', { name: /^50% of 2 samples/ }).first()).toBeVisible()
  await expect(results.getByText('flaky', { exact: true }).first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Run laboratory experiment' })).toBeFocused()
  await page.setViewportSize({ width: 1440, height: 1400 })
  await results.screenshot({ path: `${screenshots}/18-laboratory-live-trials.png` })
  await page.setViewportSize({ width: 390, height: 844 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390)
  expect(runs).toBe(3)
})

test('cancelling during the simulation pause does not start another trial', async ({ page }) => {
  await openLaboratory(page, false)
  await page.evaluate(() => {
    const testWindow = window as Window & {
      __trialPauseCaptured?: boolean
      __releaseTrialPause?: () => void
    }
    const nativeSetTimeout = window.setTimeout.bind(window)
    window.setTimeout = ((handler: TimerHandler, timeout?: number, ...args: unknown[]) => {
      if (timeout === undefined && !testWindow.__trialPauseCaptured) {
        testWindow.__trialPauseCaptured = true
        testWindow.__releaseTrialPause = () => {
          window.setTimeout = nativeSetTimeout
          if (typeof handler === 'function') handler(...args)
        }
        return 0
      }
      return nativeSetTimeout(handler, timeout, ...args)
    }) as typeof window.setTimeout
  })
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('3')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await expect(page.getByText('Trial 1 of 3 is running.')).toBeVisible()
  await page.getByRole('button', { name: 'Cancel trials' }).click()
  await page.evaluate(() => {
    const testWindow = window as Window & { __releaseTrialPause?: () => void }
    testWindow.__releaseTrialPause?.()
  })
  await expect(page.getByText('Cancelled before the first trial was complete.')).toBeVisible()
  await expect(page.getByRole('region', { name: 'Trial results' })).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Evidence report' })).toHaveCount(0)
})

test('a failed replacement run cannot reuse a cancelled passing trial as its baseline', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  let runs = 0
  let startThirdTrial!: () => void
  const thirdTrialStarted = new Promise<void>(resolve => { startThirdTrial = resolve })
  await page.route('**/api/lab/run', async route => {
    runs++
    if (runs === 3) { startThirdTrial(); return }
    if (runs === 4) return route.fulfill({ status: 500, json: { error: 'run failed' } })
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: { ...result, outcome: 'pass', runs: result.runs.map(run => ({ ...run, simulation: false, outcome: 'pass', assertions: run.assertions.map(a => ({ ...a, outcome: 'pass' })) })) } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('4')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await thirdTrialStarted
  await page.getByRole('button', { name: 'Cancel trials' }).click()
  await expect(page.getByRole('region', { name: 'Trial results' }).getByText(/2 of 4 trials completed, then cancelled/)).toBeVisible()

  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await expect(page.getByRole('alert')).toBeVisible()
  await page.getByRole('button', { name: 'Save as test' }).click()
  await expect(page.getByText('Saved as a regression test. Credentials and raw agent output are excluded.')).toBeVisible()
  await expect.poll(() => page.evaluate(() => {
    const stored = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return stored.tests?.length ?? 0
  })).toBe(1)
  const baseline = await page.evaluate(() => {
    const stored = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return stored.tests?.[0]?.baselineOutcome
  })
  expect(baseline).toBeUndefined()
  expect(runs).toBe(4)
})

test('failed trace judging cannot reuse a cancelled passing trial as its baseline', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  let runs = 0
  let startThirdTrial!: () => void
  const thirdTrialStarted = new Promise<void>(resolve => { startThirdTrial = resolve })
  await page.route('**/api/lab/run', async route => {
    runs++
    if (runs === 3) { startThirdTrial(); return }
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: { ...result, outcome: 'pass', runs: result.runs.map(run => ({ ...run, simulation: false, outcome: 'pass', assertions: run.assertions.map(a => ({ ...a, outcome: 'pass' })) })) } })
  })
  await page.route('**/api/lab/shadow', route => route.fulfill({ status: 500, json: { error: 'shadow failed' } }))

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('4')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
  await thirdTrialStarted
  await page.getByRole('button', { name: 'Cancel trials' }).click()
  await expect(page.getByRole('region', { name: 'Trial results' }).getByText(/2 of 4 trials completed, then cancelled/)).toBeVisible()

  const panel = page.getByRole('region', { name: 'Captured trace' })
  await panel.getByLabel('Trace file (JSON)').setInputFiles({ name: 'trace.json', mimeType: 'application/json', buffer: Buffer.from('{}') })
  await panel.getByRole('button', { name: 'Judge without injecting faults' }).click()
  await expect(page.getByRole('alert')).toBeVisible()
  await expect(panel.getByRole('button', { name: 'Judge without injecting faults' })).toBeEnabled()
  await expect(page.getByRole('region', { name: 'Trial results' })).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Evidence report' })).toHaveCount(0)

  await page.getByRole('button', { name: 'Save as test' }).click()
  await expect(page.getByText('Saved as a regression test. Credentials and raw agent output are excluded.')).toBeVisible()
  await expect.poll(() => page.evaluate(() => {
    const stored = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return stored.tests?.length ?? 0
  })).toBe(1)
  const baseline = await page.evaluate(() => {
    const stored = JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}')
    return stored.tests?.[0]?.baselineOutcome
  })
  expect(baseline).toBeUndefined()
  expect(runs).toBe(3)
})

test('an unclear decision stays in the review queue until somebody settles it', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  await openLaboratory(page)

  await queue(page).getByLabel('Decision').selectOption('unclear')
  await queue(page).getByRole('button', { name: 'Save decision' }).click()

  await expect(queue(page).getByText(/Earlier decisions/)).toBeVisible()
  await expect(queue(page).getByRole('button', { name: 'Save decision' })).toBeVisible()
  await queue(page).getByLabel('Decision').selectOption('fail')
  await queue(page).getByRole('button', { name: 'Save decision' }).click()
  await expect(queue(page).getByRole('button', { name: 'Save decision' })).toHaveCount(0)
})

test('oversized history and labelled-case responses are read again in smaller parts', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  const padding = ' '.repeat(10_000_001)
  const limits: string[] = []
  await page.route('**/api/lab/history?*', route => {
    const limit = new URL(route.request().url()).searchParams.get('limit')!
    limits.push(`history ${limit}`)
    return Number(limit) > 25 ? route.fulfill({ contentType: 'application/json', body: padding }) : route.fallback()
  })
  const tests = Array.from({ length: 60 }, (_, index) => ({ id: `labelled-${index}`, name: `Case ${index}`, definition: undecided, baselineOutcome: 'fail' }))
  await page.route('**/api/lab/history/labelled-cases?*', route => {
    const query = new URL(route.request().url()).searchParams
    const limit = Number(query.get('limit'))
    const offset = Number(query.get('offset'))
    limits.push(`cases ${limit}@${offset}`)
    return limit > 25 ? route.fulfill({ contentType: 'application/json', body: padding })
      : route.fulfill({ json: { schemaVersion: 1, tests: tests.slice(offset, offset + limit) } })
  })

  await openLaboratory(page)
  await expect(team(page).getByText(/Showing 5 of 5 records/)).toBeVisible()
  await queue(page).getByRole('button', { name: 'Add labelled cases to the local suite' }).click()

  await expect(queue(page).getByText(/Added 60 cases to the saved regression tests/)).toBeVisible()
  expect(limits).toContain('history 25')
  expect(limits.filter(item => item.startsWith('cases'))).toEqual(['cases 100@0', 'cases 50@0', 'cases 25@0', 'cases 25@25', 'cases 25@50'])
})

test('a trial with a missing assertion result is not counted', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  await page.route('**/api/lab/run', route => {
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: { ...result, runs: result.runs.map(run => ({ ...run, simulation: false, assertions: run.assertions.slice(1) })) } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('spinbutton', { name: 'Trials', exact: true }).fill('3')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()

  await expect(page.getByRole('alert')).toContainText('so it was not counted')
  await expect(page.getByRole('region', { name: 'Trial results' })).toHaveCount(0)
})

test('a result that did not reach the shared history says so', async ({ page }) => {
  await mockServer(page, { protectedServer: false })
  await page.route('**/api/lab/run', route => {
    const { definition } = route.request().postDataJSON()
    const result: LabResult = { ...simulateLab({ ...definition, transport: 'simulation' }), definition }
    return route.fulfill({ json: { ...result, sharedHistoryRecorded: false } })
  })

  await openLaboratory(page)
  await page.getByLabel('Agent endpoint', { exact: true }).fill('https://agent.example/run')
  await page.getByRole('button', { name: 'Run laboratory experiment' }).click()

  await expect(page.getByRole('region', { name: 'Evidence report' }).getByRole('alert'))
    .toContainText('could not confirm that this evidence was saved')
})

test('labelled cases accept large responses and incompatible score layouts are not compared', async ({ page }) => {
  await openLaboratory(page)

  const checked = await page.evaluate(async () => {
    const original = window.fetch
    try {
      const team = await import('/src/teamLab.ts')
      const definition = {
        schemaVersion: 1, name: 'Large labelled case', scenario: 's'.repeat(8_000), connector: 'crm', operation: 'create',
        executionMode: 'single', transport: 'simulation', faults: [], latencyMs: 0, toolTimeoutMs: 30_000,
        maxRetries: 0, retryDelayMs: 0,
        turns: Array.from({ length: 10 }, () => ({ message: 't'.repeat(4_000), reauthenticate: false })),
        assertions: [], evaluator: { kind: 'evidence', version: 1 },
      }
      const tests = Array.from({ length: 50 }, (_, i) => ({ id: `case-${i}`, name: `Case ${i}`, definition }))
      window.fetch = async () => new Response(JSON.stringify({ schemaVersion: 1, tests }), {
        status: 200,
        headers: { 'content-type': 'application/json' },
      })
      const labelled = await team.teamApi.labelledCases()
      const labelledAccepted = labelled.length === 50
      const incompatible = team.scoreChange([0], [100, 0])
      return { labelledAccepted, incompatible }
    } finally {
      window.fetch = original
    }
  })

  expect(checked).toEqual({ labelledAccepted: true, incompatible: null })
  await expect(page.getByText(/Scripted offline trials are deterministic; backend model runs can vary/)).toHaveCount(0)
})
