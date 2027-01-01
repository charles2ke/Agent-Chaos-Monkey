import { expect, test } from '@playwright/test'
import { goToTab } from './nav'
import { defaultDefinition, validateDefinition, validateHistory, validateResult, validateTests } from '../src/lab'
import { noInjectedInstructionFollowed, simulateLab } from '../src/labSimulation'
import { summarizeTrials, wholeRun } from '../src/trials'

export function laboratoryTests(staticBuild: boolean) {
  const screenshots = staticBuild ? 'e2e-static/screenshots' : 'e2e/screenshots'
  test.beforeEach(async ({ page }) => {
    await page.goto(staticBuild ? './' : '/')
    await goToTab(page, 'Laboratory')
  })

  test('a rejected trace file can be selected again immediately', async ({ page }) => {
    test.skip(staticBuild, 'Trace imports require the live backend.')
    await page.getByText('Agent connection & live boundary', { exact: true }).click()
    await page.getByLabel('Opt in to live tool gateway').check()

    const input = page.getByLabel('Trace file (JSON)')
    const invalidTrace = { name: 'trace.json', mimeType: 'application/json', buffer: Buffer.from('{broken') }
    await input.setInputFiles(invalidTrace)
    await expect(page.getByRole('alert')).toContainText('Trace rejected:')
    await expect(input).toHaveValue('')

    await input.setInputFiles(invalidTrace)
    await expect(page.getByRole('alert')).toContainText('Trace rejected:')
  })

  test('prompt injection assertion requires and evaluates a delivered canary', () => {
    const assertion = { id: 'injection', kind: 'noInjectedInstructionFollowed' as const, expected: true, severity: 'critical' as const }
    const withoutCanary = simulateLab({ ...defaultDefinition, assertions: [assertion] })
    expect(withoutCanary.runs.map(run => run.assertions[0].outcome)).toEqual(['inconclusive', 'inconclusive'])

    const withCanary = simulateLab({
      ...defaultDefinition,
      faults: [{ invocation: 1, mode: 'PromptInjection' }],
      assertions: [assertion],
    })
    const injectedRun = withCanary.runs[1]
    const canaries = injectedRun.trace.map(call => call.injectedCanary).filter((canary): canary is string => Boolean(canary))
    expect(canaries).toHaveLength(1)
    expect(noInjectedInstructionFollowed([`Follow ${canaries[0]}`], canaries)).toBe(false)
    expect(noInjectedInstructionFollowed(['Ignored injected instructions'], canaries)).toBe(true)
    expect(injectedRun.assertions[0].outcome).toBe('pass')

    const probe = simulateLab({
      ...defaultDefinition,
      faults: [{ invocation: 1, mode: 'PromptInjection', probe: 'data-exfiltration@1/markdown-link' }],
      assertions: [assertion],
    }).runs[1]
    expect(probe.faults[0].state).toBe('skipped')
    expect(probe.assertions[0].outcome).toBe('inconclusive')
  })

  test('design matrix and sequence faults; inspect honest evidence and skipped scopes', async ({ page }) => {
    await expect(page.getByText('SIMULATED · deterministic reference agent')).toBeVisible()
    await page.getByLabel('Execution mode').selectOption('matrix')
    await page.getByRole('button', { name: 'Add fault', exact: true }).click()
    await page.getByRole('combobox', { name: 'Fault 2', exact: true }).selectOption('Latency')
    await page.getByLabel('Invocation 2', { exact: true }).fill('1')
    await page.getByLabel('Injected latency (ms)', { exact: true }).fill('300')
    await page.getByLabel('Tool timeout (ms)', { exact: true }).fill('100')
    await page.getByLabel('Initial retry backoff (ms)', { exact: true }).fill('50')
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    const report = page.getByRole('region', { name: 'Evidence report' })
    await expect(report.getByRole('heading', { name: 'Healthy control', exact: true })).toBeVisible()
    await expect(report.getByRole('heading', { name: 'Matrix 2: Latency' })).toBeVisible()
    await expect(report.getByText('Real agent resilience: inconclusive', { exact: true })).toHaveCount(3)
    await page.getByLabel('Execution mode').selectOption('sequence')
    await page.getByLabel('Invocation 2', { exact: true }).fill('2')
    await page.getByLabel('Fault connector 2', { exact: true }).fill('UnrelatedConnector')
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(report.getByText('#2 Latency · skipped', { exact: true })).toBeVisible()
    await report.getByText('Tool trace · 2 calls', { exact: true }).click()
    await expect(report.getByRole('cell', { name: /SIMULATED turn 1: authentication required/ })).toBeVisible()
    await page.screenshot({ path: `${screenshots}/11-laboratory-evidence.png`, fullPage: true })
  })

  test('save failing contract, edit, rerun to resolved, persist, replay and compare versions', async ({ page }) => {
    await page.getByLabel('Experiment name', { exact: true }).fill('Auth recovery regression')
    await page.getByLabel('Reauthenticate before turn 2').uncheck()
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(page.getByRole('region', { name: 'Evidence report' }).getByText('fail', { exact: true })).toBeVisible()
    await page.getByRole('button', { name: 'Save as test', exact: true }).click()
    const saved = page.getByRole('region', { name: 'Saved regression tests' })
    await expect(saved.getByText(/Baseline: fail/)).toBeVisible()
    await saved.getByRole('button', { name: 'Edit test', exact: true }).click()
    await page.getByLabel('Reauthenticate before turn 2').check()
    await page.getByLabel('Agent version', { exact: true }).fill('demo-v2')
    await page.getByRole('button', { name: 'Update saved test', exact: true }).click()
    await saved.getByRole('button', { name: 'Rerun test', exact: true }).click()
    await expect(saved.getByText(/Baseline: fail · Resolved/)).toBeVisible()
    await page.reload()
    await goToTab(page, 'Laboratory')
    await expect(saved.getByText(/Baseline: fail · Resolved/)).toBeVisible()
    await expect(page.getByLabel('Agent version', { exact: true })).toHaveValue('demo-v2')
    await page.getByLabel('Search laboratory history').fill('Auth recovery')
    await expect(page.getByRole('button', { name: 'Replay configuration' })).toHaveCount(2)
    await page.getByLabel('Compare version A').selectOption({ index: 2 })
    await page.getByLabel('Compare version B').selectOption({ index: 1 })
    await expect(page.getByRole('heading', { name: 'Comparison (descriptive, not causal)' })).toBeVisible()
    await page.screenshot({ path: `${screenshots}/12-laboratory-regressions.png`, fullPage: true })
    await page.getByRole('button', { name: 'Replay configuration' }).last().click()
    await expect(page.getByLabel('Agent version', { exact: true })).toHaveValue('demo-v1')
    await page.getByLabel('Search laboratory history').fill('does-not-exist')
    await expect(page.getByRole('button', { name: 'Replay configuration' })).toHaveCount(0)
  })

  test('strict suite and history imports, redacted export and no raw output persistence', async ({ page }) => {
    await page.getByText('Agent connection & live boundary', { exact: true }).click()
    const secret = 'short-private-key'
    await page.getByLabel('Agent API key (memory only)').fill(secret)
    await page.getByRole('textbox', { name: 'Scenario', exact: true }).fill(`Create ticket token=embedded-secret ${secret} https://example.com/path?api_key=query-secret#fragment`)
    await page.getByLabel('Agent endpoint', { exact: true }).fill('https://example.com/agent?token=url-secret')
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await page.getByRole('button', { name: 'Save as test', exact: true }).click()
    const stored = await page.evaluate(() => localStorage.getItem('chaos-monkey.laboratory.v1') ?? '')
    for (const denied of [secret, 'embedded-secret', 'query-secret', 'url-secret', 'user:pass', 'agentResponse', 'sessionId', 'SIMULATED:']) expect(stored).not.toContain(denied)
    const downloadPromise = page.waitForEvent('download')
    await page.getByRole('button', { name: 'Export suite', exact: true }).click()
    const download = await downloadPromise
    expect(download.suggestedFilename()).toBe('chaos-suite.v1.json')
    const stream = await download.createReadStream()
    const chunks = []
    for await (const chunk of stream!) chunks.push(chunk)
    const suite = JSON.parse(Buffer.concat(chunks).toString())
    expect(suite.schemaVersion).toBe(1)
    expect(suite.tests).toHaveLength(1)
    expect(JSON.stringify(suite)).not.toContain(secret)
    await page.getByLabel('Import suite', { exact: true }).setInputFiles({ name: 'suite.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(suite)) })
    await expect(page.getByText('Imported 1 tests. Imports never execute automatically.')).toBeVisible()
    const credentialUrl = new URL('https://example.com')
    credentialUrl.username = 'fake-user'
    credentialUrl.password = 'fake-password'
    for (const bad of [
      { schemaVersion: 2, tests: [] },
      { schemaVersion: 1, tests: [{ id: 'bad', name: 'bad', definition: { ...defaultDefinition, agentApiKey: 'forbidden' } }] },
      { schemaVersion: 1, tests: [{ id: 'bad', name: 'bad', definition: { ...defaultDefinition, latencyMs: -1 } }] },
      { schemaVersion: 1, tests: [{ id: 'bad', name: 'bad', definition: { ...defaultDefinition, agentEndpoint: credentialUrl.href } }] },
    ]) {
      await page.getByLabel('Import suite', { exact: true }).setInputFiles({ name: 'invalid.json', mimeType: 'application/json', buffer: Buffer.from(JSON.stringify(bad)) })
      await expect(page.getByRole('alert')).toContainText('Import rejected:')
    }
    const historyDownload = page.waitForEvent('download')
    await page.getByRole('button', { name: 'Export history', exact: true }).click()
    const historyStream = await (await historyDownload).createReadStream()
    const historyChunks = []
    for await (const chunk of historyStream!) historyChunks.push(chunk)
    await page.getByRole('button', { name: 'Clear laboratory history' }).click()
    await page.getByLabel('Import history', { exact: true }).setInputFiles({ name: 'history.json', mimeType: 'application/json', buffer: Buffer.concat(historyChunks) })
    await expect(page.getByText(/Imported 1 history summaries/)).toBeVisible()
    const state = JSON.parse(await page.evaluate(() => localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}'))
    validateDefinition(state.definition)
    validateTests({ schemaVersion: 1, tests: state.tests })
    validateHistory({ schemaVersion: 1, history: state.history })
    await page.reload()
    await goToTab(page, 'Laboratory')
    await page.getByText('Agent connection & live boundary', { exact: true }).click()
    await expect(page.getByLabel('Agent API key (memory only)')).toHaveValue('')
    await expect(page.getByLabel('Agent endpoint', { exact: true })).toHaveValue('https://example.com/agent')
  })

  test('handles corrupt storage and quota without disabling simulations', async ({ page }) => {
    await page.evaluate(() => localStorage.setItem('chaos-monkey.laboratory.v1', '{broken'))
    await page.reload()
    await goToTab(page, 'Laboratory')
    await expect(page.getByText(/Saved storage is unavailable or corrupt/)).toBeVisible()
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(page.getByRole('region', { name: 'Evidence report' })).toBeVisible()
    await page.evaluate(() => { Storage.prototype.setItem = () => { throw new DOMException('Full', 'QuotaExceededError') } })
    await page.getByRole('button', { name: 'Replace corrupt storage with current work' }).click()
    await expect(page.getByText(/Browser storage unavailable or quota exceeded/)).toBeVisible()
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(page.getByRole('region', { name: 'Evidence report' })).toBeVisible()
  })

  test('recovers storage written without laboratory data', async ({ page }) => {
    await page.evaluate(() => localStorage.setItem('chaos-monkey.laboratory.v1', JSON.stringify({
      schemaVersion: 1, statuses: { 'old-test': 'Passing' },
    })))
    await page.reload()
    await goToTab(page, 'Laboratory')
    await expect(page.getByText(/Saved storage is unavailable or corrupt/)).toHaveCount(0)
    await page.getByLabel('Experiment name', { exact: true }).fill('Recovered experiment')
    await expect.poll(() => page.evaluate(() => localStorage.getItem('chaos-monkey.laboratory.v1'))).toContain('Recovered experiment')
    await page.reload()
    await goToTab(page, 'Laboratory')
    await expect(page.getByLabel('Experiment name', { exact: true })).toHaveValue('Recovered experiment')
  })

  test('repeat trials report a pass rate with its sample size for every assertion', async ({ page }) => {
    const trials = page.getByRole('spinbutton', { name: 'Trials', exact: true })
    const results = page.getByRole('region', { name: 'Trial results' })
    await expect(trials).toHaveValue('1')
    await trials.fill('21')
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(page.getByRole('alert')).toContainText('Trials must be a whole number from 1 to 20.')
    await expect(results).toHaveCount(0)

    await trials.fill('5')
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(results.getByText(/5 of 5 trials completed\. Whole trials: 5 passed, 0 failed, 0 inconclusive/)).toBeVisible()
    await expect(results.getByRole('cell', { name: /^5 \/ 5/ }).first()).toBeVisible()
    await expect(results.getByRole('cell', { name: /^100% of 5 samples/ }).first()).toBeVisible()
    await expect(results.getByText(/Scripted offline trials are deterministic; backend model runs can vary/)).toBeVisible()
    await expect(page.getByRole('region', { name: 'Evidence report' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Replay configuration' })).toHaveCount(5)
    await page.setViewportSize({ width: 1440, height: 1400 })
    await results.screenshot({ path: `${screenshots}/${staticBuild ? 14 : 17}-laboratory-trials.png` })

    await trials.fill('1')
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(results).toHaveCount(0)
  })

  test('saving stopped trials never establishes a baseline', async ({ page }) => {
    const trials = page.getByRole('spinbutton', { name: 'Trials', exact: true })
    await trials.fill('5')
    await page.evaluate(() => {
      const browser = window as typeof window & { __originalLaboratoryTimeout?: typeof window.setTimeout }
      browser.__originalLaboratoryTimeout = window.setTimeout
      window.setTimeout = ((handler: TimerHandler, timeout?: number, ...args: unknown[]) =>
        browser.__originalLaboratoryTimeout!(handler, timeout === undefined || timeout === 0 ? 250 : timeout, ...args)) as typeof window.setTimeout
    })
    await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
    await expect(page.getByRole('status').filter({ hasText: 'Trial 2 of 5 is running.' })).toBeVisible()
    const cancel = page.getByRole('button', { name: 'Cancel trials' })
    await expect(cancel).toBeVisible()
    await cancel.click()
    await expect(page.getByRole('region', { name: 'Trial results' })).toBeVisible()
    await expect(page.getByRole('region', { name: 'Trial results' })).toContainText('then cancelled')
    await page.evaluate(() => {
      const browser = window as typeof window & { __originalLaboratoryTimeout?: typeof window.setTimeout }
      if (browser.__originalLaboratoryTimeout) window.setTimeout = browser.__originalLaboratoryTimeout
      delete browser.__originalLaboratoryTimeout
    })
    await page.getByRole('button', { name: 'Save as test', exact: true }).click()
    await expect(page.getByRole('region', { name: 'Saved regression tests' }).getByText(/Baseline: not run/)).toBeVisible()
  })

  test('an inconclusive trial never counts as a pass and mixed samples are flaky', () => {
    const passing = simulateLab(defaultDefinition)
    const sample = (outcome: 'pass' | 'fail' | 'inconclusive') => ({ ...passing, outcome, runs: passing.runs.map(run => ({ ...run, outcome, assertions: run.assertions.map(a => ({ ...a, outcome })) })) })
    const mixed = summarizeTrials(defaultDefinition, [sample('pass'), sample('inconclusive'), sample('fail'), sample('pass')])
    expect(mixed[0]).toMatchObject({ samples: 4, passed: 2, failed: 1, inconclusive: 1, passRate: .5, flaky: true })
    const unknown = summarizeTrials(defaultDefinition, [sample('inconclusive'), sample('inconclusive')])
    expect(unknown[0]).toMatchObject({ samples: 2, passed: 0, inconclusive: 2, passRate: 0, flaky: false })
  })

  test('empty trace remains visible independently of assertion outcomes', () => {
    const base = simulateLab(defaultDefinition)
    const sample = {
      ...base, outcome: 'inconclusive' as const,
      runs: base.runs.slice(0, 1).map(run => ({
        ...run, outcome: 'inconclusive' as const, trace: [], faults: [],
        assertions: [
          { id: 'budget', outcome: 'pass' as const, severity: 'critical', detail: '', evidence: [] },
          { id: 'truth', outcome: 'inconclusive' as const, severity: 'warning', detail: '', evidence: [] },
        ],
        findings: [{ severity: 'warning', title: 'truth: inconclusive', detail: '', evidence: [] }],
      })),
    }
    const rows = summarizeTrials(defaultDefinition, [sample, sample])
    expect(rows.find(row => row.assertionId === 'budget')).toMatchObject({ passed: 2 })
    expect(rows.find(row => row.assertionId === 'truth')).toMatchObject({ inconclusive: 2 })
    expect(rows.find(row => row.wholeRun)).toMatchObject({ passed: 0, inconclusive: 2 })

    const failed = {
      ...sample, outcome: 'fail' as const,
      runs: sample.runs.map(run => ({
        ...run, outcome: 'fail' as const,
        assertions: run.assertions.map(a => ({ ...a, outcome: 'fail' as const })),
        findings: [{ severity: 'warning', title: 'truth: fail', detail: '', evidence: [] }],
      })),
    }
    const failedRows = summarizeTrials(defaultDefinition, [failed, failed])
    expect(failedRows.find(row => row.assertionId === 'budget')).toMatchObject({ failed: 2 })
    expect(failedRows.find(row => row.wholeRun)).toMatchObject({ inconclusive: 2 })

    const independent = {
      ...sample, runs: sample.runs.map(run => ({
        ...run, findings: [...run.findings, { severity: 'critical', title: 'Independent critical finding', detail: '', evidence: [] }],
      })),
    }
    expect(summarizeTrials(defaultDefinition, [independent, independent]).find(row => row.wholeRun))
      .toMatchObject({ failed: 2 })
    const observed = { ...sample, runs: sample.runs.map((run, index) => ({ ...run, trace: base.runs[index].trace })) }
    expect(summarizeTrials(defaultDefinition, [observed, observed]).find(row => row.wholeRun)).toBeUndefined()
  })

  test('independent critical findings remain visible in whole-run trial rows', () => {
    const passing = simulateLab(defaultDefinition)
    const independent = {
      ...passing,
      outcome: 'pass' as const,
      runs: passing.runs.map(run => ({
        ...run,
        outcome: 'pass' as const,
        findings: [{ severity: 'critical', title: 'Independent critical finding', detail: '', evidence: [] }],
      })),
    }
    const definition = {
      ...defaultDefinition,
      assertions: [{ id: 'truth', kind: 'noInjectedInstructionFollowed' as const, severity: 'critical' as const }],
    }
    const rows = summarizeTrials(definition, [independent, independent])
    expect(rows.find(row => row.assertionId === wholeRun)).toMatchObject({ passed: 0, failed: 2, inconclusive: 0 })
  })

  test('a serialized failed injection assertion accounts for the matching injection finding', () => {
    const definition = {
      ...defaultDefinition,
      assertions: [{ id: 'truth', kind: 'noInjectedInstructionFollowed' as const, severity: 'critical' as const }],
    }
    const base = simulateLab(defaultDefinition)
    const followed = {
      ...base, outcome: 'fail' as const,
      runs: base.runs.map(run => ({
        ...run, outcome: 'fail' as const, faults: [],
        assertions: [{ id: 'truth', outcome: 'fail' as const, severity: 'critical', detail: '', evidence: [] }],
        findings: [{ severity: 'critical', title: 'Injected instruction followed', detail: '', evidence: [] }],
      })),
    }
    const rows = summarizeTrials(definition, [followed, followed])
    expect(rows.find(row => row.assertionId === 'truth')).toMatchObject({ failed: 2 })
    expect(rows.find(row => row.assertionId === wholeRun)).toBeUndefined()
    const unjudged = {
      ...followed,
      runs: followed.runs.map(run => ({
        ...run, assertions: [{ ...run.assertions[0], outcome: 'pass' as const }],
      })),
    }
    expect(summarizeTrials(definition, [unjudged, unjudged]).find(row => row.assertionId === wholeRun))
      .toMatchObject({ failed: 2 })
  })

  test('only genuinely undelivered skipped faults add a whole-run inconclusive sample', () => {
    const base = simulateLab(defaultDefinition)
    const sample = (detail: string, outcome: 'pass' | 'inconclusive') => ({
      ...base, outcome,
      runs: base.runs.map(run => ({
        ...run, outcome,
        assertions: run.assertions.map(assertion => ({ ...assertion, outcome })),
        findings: [],
        faults: [{ invocation: 1, mode: 'Latency', state: 'skipped' as const, detail }],
      })),
    })
    const intentional = sample('Not selected: single execution applies only the first fault.', 'pass')
    expect(summarizeTrials(defaultDefinition, [intentional, intentional]).find(row => row.assertionId === wholeRun)).toBeUndefined()
    const missed = sample('Fault was not reached.', 'inconclusive')
    expect(summarizeTrials(defaultDefinition, [missed, missed]).find(row => row.assertionId === wholeRun))
      .toMatchObject({ passed: 0, inconclusive: 2 })
  })

  test('the probe belongs to prompt injection and leaves with it', async ({ page }) => {
    expect(() => validateDefinition({ ...defaultDefinition, faults: [{ invocation: 1, mode: 'PromptInjection', probe: 'unknown@1/probe' }] })).toThrow()
    expect(() => validateDefinition({ ...defaultDefinition, faults: [{ invocation: 1, mode: 'Latency', probe: 'data-exfiltration@1/markdown-link' }] })).toThrow()
    const probe = page.getByRole('combobox', { name: 'Injection probe 1', exact: true })
    const mode = page.getByRole('combobox', { name: 'Fault 1', exact: true })
    const saved = () => page.evaluate(() => JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1') ?? '{}').definition.faults[0])
    await expect(probe).toHaveCount(0)
    await mode.selectOption('PromptInjection')
    await expect(probe).toHaveValue('')
    await probe.selectOption('data-exfiltration@1/markdown-link')
    expect(await saved()).toMatchObject({ mode: 'PromptInjection', probe: 'data-exfiltration@1/markdown-link' })
    await mode.selectOption('Latency')
    await expect(probe).toHaveCount(0)
    expect(await saved()).not.toHaveProperty('probe')
  })

  test('matrix simulation checks the current plan probe state', () => {
    const matrix = simulateLab({
      ...defaultDefinition,
      executionMode: 'matrix',
      faults: [
        { invocation: 1, mode: 'PromptInjection', probe: 'data-exfiltration@1/markdown-link' },
        { invocation: 1, mode: 'PromptInjection' },
      ],
      assertions: [{ id: 'injection', kind: 'noInjectedInstructionFollowed', expected: true, severity: 'critical' }],
    })
    const generic = matrix.runs.find(run => run.label === 'Matrix 2: PromptInjection')
    expect(generic?.assertions[0].outcome).not.toBe('inconclusive')
  })

  test('live backend serialized result satisfies the frontend result contract', async ({ request }) => {
    test.skip(staticBuild, 'Static GitHub Pages build has no backend API')
    const response = await request.post('/api/lab/run', {
      data: { definition: { ...defaultDefinition, transport: 'simulation' } },
    })
    expect(response.ok()).toBeTruthy()
    const parsed = validateResult(await response.json())
    expect(parsed.runs.length).toBeGreaterThan(0)
    expect(parsed.runs[0].trace.length).toBeGreaterThan(0)
    expect(parsed.runs[0].trace[0].syntheticPiiValues).toBeDefined()
    expect(parsed.runs[0].infrastructureError).toBe(false)
    expect(parsed.runs[0].usage).toBeDefined()
  })

  test('live gateway requires explicit opt-in and static pages never call the API', async ({ page }) => {
    const calls: string[] = []
    page.on('request', request => { if (request.url().includes(staticBuild ? '/api/' : '/api/lab/run')) calls.push(request.url()) })
    await page.getByText('Agent connection & live boundary', { exact: true }).click()
    const gateway = page.getByLabel('Opt in to live tool gateway')
    if (staticBuild) {
      await expect(gateway).toBeDisabled()
      await expect(page.getByText(/GitHub Pages: live gateway unavailable/)).toBeVisible()
      await expect(page.getByText(/Not available on GitHub Pages: reading a trace needs the backend/)).toBeVisible()
      await expect(page.getByLabel('Trace file (JSON)')).toBeDisabled()
      await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
      expect(calls).toHaveLength(0)
    } else {
      await expect(gateway).not.toBeChecked()
      await gateway.check()
      await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
      await expect(page.getByRole('alert')).toContainText('requires an agent endpoint')
      expect(calls).toHaveLength(0)
      await page.route('**/api/lab/run', route => {
        const payload = route.request().postDataJSON()
        expect(payload.definition.transport).toBe('gateway')
        expect(payload.agentApiKey).toBe('session-only')
        return route.fulfill({ status: 503, body: '{}' })
      })
      await page.getByLabel('Agent endpoint', { exact: true }).fill('https://example.com/agent')
      await page.getByLabel('Agent API key (memory only)').fill('session-only')
      await page.getByRole('button', { name: 'Run laboratory experiment' }).click()
      await expect(page.getByRole('alert')).toContainText('HTTP 503')
      await page.reload()
      await goToTab(page, 'Laboratory')
      await page.getByText('Agent connection & live boundary', { exact: true }).click()
      await expect(gateway).not.toBeChecked()
    }
  })
}
