import { expect, test } from '@playwright/test'
import { readFileSync } from 'node:fs'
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
