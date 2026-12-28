import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import { redact, safeDefinition, safeIdentifier } from '../frontend/src/lab.ts'

// LabHistoryTests.cs checks the same file against the API, so exported and stored records are redacted alike.
const cases = JSON.parse(readFileSync(new URL('../backend/ChaosMonkey.Tests/redaction-cases.json', import.meta.url), 'utf8'))

test('the browser redacts the shared cases exactly as the API does', () => {
  assert.ok(cases.text.length > 10)
  for (const { input, secrets, output } of cases.text) assert.equal(redact(input, secrets), output)
  for (const { input, secrets, output } of cases.identifiers) assert.equal(safeIdentifier(input, secrets), output)
  const { input, secrets, output } = cases.definition
  assert.deepEqual(JSON.parse(JSON.stringify(safeDefinition(input, secrets))), output)
})
