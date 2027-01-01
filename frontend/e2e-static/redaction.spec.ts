import { expect, test } from '@playwright/test'
import { readFileSync } from 'node:fs'
import { goToTab } from '../e2e-support/nav'
import { redact, safeDefinition, safeIdentifier } from '../src/lab'

// LabHistoryTests.cs checks the same file against the API, so exported and stored records are redacted alike.
const cases = JSON.parse(readFileSync(new URL('../../backend/ChaosMonkey.Tests/redaction-cases.json', import.meta.url), 'utf8'))

test('the browser redacts the shared cases exactly as the API does', () => {
  expect(cases.text.length).toBeGreaterThan(10)
  for (const { input, secrets, output } of cases.text) expect(redact(input, secrets)).toBe(output)
  for (const { input, secrets, output } of cases.identifiers) expect(safeIdentifier(input, secrets)).toBe(output)
  const { input, secrets, output } = cases.definition
  expect(JSON.parse(JSON.stringify(safeDefinition(input, secrets)))).toEqual(output)
})

test('browser redaction replaces the longest secret first', () => {
  expect(redact('team-key-example and team-key-example-admin', ['team-key-example', 'team-key-example-admin']))
    .toBe('[REDACTED] and [REDACTED]')
})

test('browser safeDefinition redacts twice-JSON-escaped configured keys', () => {
  const secret = 'team"access-123456'
  const once = JSON.stringify(secret).slice(1, -1)
  const twice = JSON.stringify(once).slice(1, -1)
  const definition = safeDefinition({
    schemaVersion: 1,
    name: `Nested ${twice}`,
    scenario: String.raw`Nested team\%5C\%22access-123456`,
    connector: 'crm',
    operation: 'create',
    executionMode: 'single',
    transport: 'simulation',
    faults: [],
    latencyMs: 0,
    toolTimeoutMs: 30000,
    maxRetries: 0,
    retryDelayMs: 0,
    turns: [],
    assertions: [],
  }, [secret])
  expect(definition.name).toBe('Nested [REDACTED]')
  expect(definition.scenario).toBe('Nested [REDACTED]')
})

test('browser redaction handles mixed JSON and percent escapes with UTF-16 offsets', () => {
  const secret = 'team+🚀access/key!99'
  const text =
    `Before😀 ${String.raw`{"echo":"team\u002B\ud83d\ude80access%2Fkey!99"}`} and team%2B🚀access/key!99 after🧪; ${String.raw`L%5Cu2603\ud83d\ude80R`}`
  expect(redact(text, [secret, '☃🚀']))
    .toBe('Before😀 {"echo":"[REDACTED]"} and [REDACTED] after🧪; L[REDACTED]R')
  expect(safeIdentifier(String.raw`😀team\u002B\ud83d\ude80access%2Fkey!99🚀`, [secret]))
    .toMatch(/^redacted-id-/)
  expect(safeIdentifier('team%2B🚀access/key!99', [secret])).toMatch(/^redacted-id-/)
  expect(safeIdentifier(String.raw`L%5Cu2603\ud83d\ude80R`, ['☃🚀'])).toMatch(/^redacted-id-/)
})

test('browser redacts nested percent and mixed escapes with bounded decoding', () => {
  const reviewSecret = 'team/access-key-000001'
  const reviewEncoded = 'team%252Faccess-key-000001'
  expect(redact(reviewEncoded, [reviewSecret])).toBe('[REDACTED]')
  expect(safeIdentifier(reviewEncoded, [reviewSecret])).toMatch(/^redacted-id-/)
  const secret = 'team access+🔑/end'
  const encoded = 'team+access%252B%25F0%259F%2594%2591%252Fend'
  const mixed = String.raw`team+access\u00252B%25F0%259F%2594%2591%252Fend`
  const malformed = 'team+access%25G1'
  expect(redact(`😀${encoded} ${mixed}🧪 ${malformed}`, [secret]))
    .toBe(`😀[REDACTED] [REDACTED]🧪 ${malformed}`)
  expect(safeIdentifier(encoded, [secret])).toMatch(/^redacted-id-/)
  expect(redact('%2561ba%2562a', ['aba'])).toBe('[REDACTED]')
  expect(redact(`before %${'25'.repeat(8)}2B after`, ['+'])).toBe('[REDACTED]')
})

test('agent keys stay redacted in browser storage after append and clearing', async ({ page }) => {
  const first = 'keyalpha'
  const appended = 'keyalphax'
  await page.goto('./')
  await goToTab(page, 'Laboratory')
  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  const key = page.getByLabel('Agent API key (memory only)')
  const scenario = page.getByRole('textbox', { name: 'Scenario', exact: true })
  await key.fill(first)
  await scenario.fill(`Use ${first} and ${appended}`)
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1')!).definition.scenario))
    .toBe(`Use [REDACTED] and [REDACTED]x`)
  await key.fill(appended)
  await key.clear()
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1')!).definition.scenario))
    .toBe('Use [REDACTED] and [REDACTED]')
})

test('nested Unicode escapes of agent keys are redacted in browser storage', async ({ page }) => {
  await page.goto('./')
  await goToTab(page, 'Laboratory')
  await page.getByText('Agent connection & live boundary', { exact: true }).click()
  await page.getByLabel('Agent API key (memory only)').fill('operator-key-000001')
  await page.getByRole('textbox', { name: 'Scenario', exact: true })
    .fill(String.raw`Use operator\\u002dkey-000001`)
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('chaos-monkey.laboratory.v1')!).definition.scenario))
    .toBe('Use [REDACTED]')
})

test('browser redaction preserves valid internationalized endpoints and redacts path secrets', () => {
  expect(redact('https://bücher.example/secure?access=1'))
    .toBe('https://bücher.example/secure')
  expect(redact('https://bücher.example/hooks/abcdefghijklmnopqrstuvwxyz0123/run'))
    .toBe('https://bücher.example/hooks/[REDACTED]/run')
  expect(redact('https://bücher.example:port/x')).toBe('[REDACTED URL]')
  const definition = safeDefinition({
    schemaVersion: 1,
    name: 'IDN endpoint',
    scenario: 'Call a valid endpoint',
    connector: 'crm',
    operation: 'create',
    executionMode: 'single',
    transport: 'gateway',
    faults: [],
    latencyMs: 0,
    toolTimeoutMs: 30000,
    maxRetries: 0,
    retryDelayMs: 0,
    turns: [],
    assertions: [],
    agentEndpoint: 'https://bücher.example/secure',
    evaluator: { kind: 'evidence', version: 1 },
  })
  expect(definition.agentEndpoint).toBe('https://bücher.example/secure')
})
