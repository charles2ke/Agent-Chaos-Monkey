#!/usr/bin/env node
import { readFile, mkdir, writeFile } from 'node:fs/promises'
import { resolve, join } from 'node:path'
import { describe, gateTrials, hasViolation, readBaseline, summarizeTrials, validateTrialResults } from './trials.mjs'

const usage = 'node cli/run-suite.mjs <suite.json> [--url http://localhost:5249] [--output results] [--timeout-ms 60000] [--allow-inconclusive]\n' +
  '  [--trials 10 [--min-pass-rate 0.9] [--baseline chaos-results.json --max-rate-drop 0.1]]'
const args = process.argv.slice(2)
const suitePath = args.shift()
let baseUrl = 'http://localhost:5249'
let output = 'results'
let timeoutMs = 60_000
let allowInconclusive = false
let trials = 1
let minPassRate = null
let maxRateDrop = null
let baselinePath = null
let baseline = new Map()

try {
  if (!suitePath || suitePath.startsWith('--')) throw new Error(usage)
  while (args.length) {
    const flag = args.shift()
    if (flag === '--allow-inconclusive') allowInconclusive = true
    else if (flag === '--url' && args.length) baseUrl = args.shift()
    else if (flag === '--output' && args.length) output = args.shift()
    else if (flag === '--timeout-ms' && args.length) timeoutMs = Number(args.shift())
    else if (flag === '--trials' && args.length) trials = Number(args.shift() || NaN)
    else if (flag === '--min-pass-rate' && args.length) minPassRate = Number(args.shift() || NaN)
    else if (flag === '--max-rate-drop' && args.length) maxRateDrop = Number(args.shift() || NaN)
    else if (flag === '--baseline' && args.length) baselinePath = args.shift()
    else throw new Error(usage)
  }
  const url = new URL(baseUrl)
  if (url.username || url.password || url.search || url.hash ||
      (url.protocol !== 'https:' && !(url.protocol === 'http:' &&
        ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)))) {
    throw new Error('API URL must use HTTPS (or loopback HTTP), without credentials, query, or fragment.')
  }
  if (!Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 600_000) {
    throw new Error('Timeout must be between 1 and 600000 ms.')
  }
  if (!Number.isInteger(trials) || trials < 1 || trials > 100) throw new Error('Trials must be between 1 and 100.')
  for (const [flag, rate] of [['--min-pass-rate', minPassRate], ['--max-rate-drop', maxRateDrop]]) {
    if (rate !== null && !(rate >= 0 && rate <= 1)) throw new Error(`${flag} must be between 0 and 1.`)
  }
  if (trials < 2 && (minPassRate !== null || maxRateDrop !== null || baselinePath)) {
    throw new Error('Pass rates need at least two samples; set --trials to 2 or more.')
  }
  if ((maxRateDrop === null) !== !baselinePath) throw new Error('--baseline and --max-rate-drop must be used together.')
  if (baselinePath) baseline = readBaseline(await readFile(resolve(baselinePath), 'utf8'))
} catch (error) {
  console.error(error.message)
  process.exit(2)
}

const token = process.env.CHAOS_AGENT_API_KEY
// The Chaos API's own access key, needed when the server sets Enterprise:ApiKey.
const serverKey = process.env.CHAOS_API_KEY
const secrets = [token, serverKey].filter(Boolean)
const jsonEscapeChars = { '"': 34, '\\': 92, '/': 47, b: 8, f: 12, n: 10, r: 13, t: 9 }
function secretRanges(text) {
  const ranges = []
  if (secrets.length === 0) return ranges
  const marks = new Int32Array(text.length + 1)
  const mark = (start, end) => { marks[start]++; marks[end]-- }
  for (const secret of secrets) {
    for (const spelling of [secret, JSON.stringify(secret).slice(1, -1)]) {
      for (let at = text.indexOf(spelling); at !== -1; at = text.indexOf(spelling, at + 1)) {
        mark(at, at + spelling.length)
      }
    }
  }
  // Match decoded UTF-8 bytes while retaining offsets in the original text.
  // The JSON spelling is also searched so that twice-escaped copies match after one decoding.
  for (const spelling of new Set(secrets.flatMap(secret => [secret, JSON.stringify(secret).slice(1, -1)]))) {
    const needle = Buffer.from(spelling)
    const prefix = new Uint32Array(needle.length)
    for (let i = 1, j = 0; i < needle.length; i++) {
      while (j && needle[i] !== needle[j]) j = prefix[j - 1]
      if (needle[i] === needle[j]) j++
      prefix[i] = j
    }
    const matcher = () => {
      const starts = new Uint32Array(needle.length)
      let position = 0, matched = 0
      return ({ byte, start, end }) => {
        starts[position % needle.length] = start
        while (matched && byte !== needle[matched]) matched = prefix[matched - 1]
        if (byte === needle[matched]) matched++
        if (matched === needle.length) {
          mark(starts[(position + 1 - needle.length) % needle.length], end)
          matched = prefix[matched - 1]
        }
        position++
      }
    }
    function* sourceBytes() {
      for (let sourceAt = 0; sourceAt < text.length;) {
        const start = sourceAt
        const point = text.codePointAt(sourceAt)
        const char = String.fromCodePoint(point)
        sourceAt += char.length
        if (point < 128) yield { byte: point, start, end: sourceAt, rawPlus: point === 43 }
        else for (const byte of Buffer.from(char)) yield { byte, start, end: sourceAt, rawPlus: false }
      }
    }
    function* decode(source, form, state, percent) {
      const pending = []
      let done = false
      const peek = (offset) => {
        while (pending.length <= offset && !done) {
          const next = source.next()
          done = next.done
          if (!done) pending.push(next.value)
        }
        return pending[offset]
      }
      const consume = (count) => pending.splice(0, count)
      const hexUnit = (offset) => {
        let digits = ''
        for (let i = 0; i < 4; i++) {
          const item = peek(offset + i)
          if (!item || item.byte > 127) return null
          digits += String.fromCharCode(item.byte)
        }
        return /^[0-9a-f]{4}$/i.test(digits) ? parseInt(digits, 16) : null
      }
      while (peek(0)) {
        const first = peek(0)
        const second = peek(1)
        const third = peek(2)
        if (percent && first.byte === 37 && second && third &&
            /^[0-9a-f]{2}$/i.test(String.fromCharCode(second.byte, third.byte))) {
          consume(3)
          state.changed = true
          yield { byte: parseInt(String.fromCharCode(second.byte, third.byte), 16), start: first.start, end: third.end, rawPlus: false }
          continue
        } else if (!percent && first.byte === 92 && second?.byte === 117) {
          const high = hexUnit(2)
          if (high !== null) {
            let point = high, count = 6, last = peek(5)
            if (high >= 0xd800 && high <= 0xdbff && peek(6)?.byte === 92 && peek(7)?.byte === 117) {
              const low = hexUnit(8)
              if (low !== null && low >= 0xdc00 && low <= 0xdfff) {
                point = 0x10000 + ((high - 0xd800) << 10) + low - 0xdc00
                count = 12
                last = peek(11)
              }
            }
            consume(count)
            state.changed = true
            for (const byte of Buffer.from(String.fromCodePoint(point)))
              yield { byte, start: first.start, end: last.end, rawPlus: false }
            continue
          }
        } else if (!percent && first.byte === 92 && second) {
          const escaped = jsonEscapeChars[String.fromCharCode(second.byte)]
          if (escaped !== undefined) {
            consume(2)
            state.changed = true
            yield { byte: escaped, start: first.start, end: second.end, rawPlus: false }
            continue
          }
        }
        const item = consume(1)[0]
        yield { byte: form && item.rawPlus ? 32 : item.byte, start: item.start, end: item.end, rawPlus: false }
      }
    }
    for (const form of [false, true]) {
      const sourceMatch = matcher()
      let source = (function* () {
        for (const item of sourceBytes()) {
          sourceMatch(item)
          yield item
        }
      })()
      let lastState
      // Bound the pipeline; if the final stage still decodes, fail closed.
      for (let layer = 0; layer < 8; layer++) {
        const state = { changed: false }
        lastState = state
        for (const percent of [true, false]) {
          const input = source, match = matcher()
          source = (function* () {
            for (const item of decode(input, form && layer === 0 && percent, state, percent)) {
              match(item)
              yield item
            }
          })()
        }
      }
      for (const item of source) {
        // Consume every stage, including its matcher.
        void item
      }
      if (lastState.changed) mark(0, text.length)
    }
  }
  let depth = 0, start = 0
  for (let i = 0; i <= text.length; i++) {
    const previous = depth
    depth += marks[i]
    if (previous === 0 && depth > 0) start = i
    if (previous > 0 && depth === 0) ranges.push([start, i])
  }
  return ranges
}
function scrubSecrets(text) {
  let end = 0, safe = ''
  for (const [start, stop] of secretRanges(text)) {
    if (start >= end) safe += text.slice(end, start) + '[REDACTED]'
    end = Math.max(end, stop)
  }
  return safe + text.slice(end)
}
const sensitiveKey = /^(?:agentApiKey|api[-_]?key|authorization|password|secret|token|access[-_]?token|refresh[-_]?token|cookie|credential|gatewayToken)$/i
function redact(value) {
  if (typeof value === 'string') {
    let safe = scrubSecrets(value)
    safe = safe.replace(/https?:\/\/[^\s"'<>]+/gi, (text) => {
      try {
        const url = new URL(text)
        url.username = ''
        url.password = ''
        url.search = ''
        url.hash = ''
        return url.toString()
      } catch { return '[REDACTED URL]' }
    })
    return safe.replace(/\b(?:Bearer|Basic)\s+[^\s"',;]+/gi, '[REDACTED]')
      .replace(/((?:api[-_]?key|password|secret|token|authorization)\s*["']?\s*[:=]\s*["']?)[^\s"',;}]+/gi, '$1[REDACTED]')
  }
  if (Array.isArray(value)) return value.map(redact)
  if (value && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value)
      .filter(([key]) => secretRanges(key).length === 0 && redact(key) === key)
      .map(([key, item]) => [key, sensitiveKey.test(key) ? '[REDACTED]' : redact(item)]))
  }
  return value
}

function containsCredentials(value) {
  if (!value || typeof value !== 'object') return false
  return Object.entries(value).some(([key, item]) => sensitiveKey.test(key) || containsCredentials(item))
}

function validResult(result) {
  const outcomes = ['pass', 'fail', 'inconclusive']
  return result && outcomes.includes(result.outcome) &&
    Array.isArray(result.runs) && result.runs.length > 0 &&
    result.runs.every(run => outcomes.includes(run.outcome) &&
      Array.isArray(run.trace) && Array.isArray(run.assertions) && Array.isArray(run.findings) &&
      run.assertions.every(assertion => outcomes.includes(assertion.outcome) &&
        ['critical', 'warning'].includes(assertion.severity)))
}

/** Runs a definition once and returns its checked report. */
async function runOnce(definition) {
  const response = await fetch(new URL('/api/lab/run', baseUrl), {
    method: 'POST',
    redirect: 'error',
    headers: { 'content-type': 'application/json', ...(serverKey ? { 'x-api-key': serverKey } : {}) },
    body: JSON.stringify({ definition, ...(token ? { agentApiKey: token } : {}) }),
    signal: AbortSignal.timeout(timeoutMs),
  })
  if (!response.ok) throw new Error(`API returned HTTP ${response.status}; check server configuration and suite definition.`)
  const result = await response.json()
  if (!validResult(result)) throw new Error('API returned an invalid laboratory report.')
  return result
}

const results = []
let infrastructureError = false
let criticalFailure = false
let inconclusive = false
let criticalRowsWithoutTwoPasses = false
try {
  const text = await readFile(resolve(suitePath), 'utf8')
  if (Buffer.byteLength(text) > 2_000_000) throw new Error('Suite exceeds 2 MB.')
  const suite = JSON.parse(text)
  if (suite.schemaVersion !== 1 || !Array.isArray(suite.tests) ||
      !suite.tests.length || suite.tests.length > 100) {
    throw new Error('Expected a version 1 suite containing 1–100 tests.')
  }
  if (containsCredentials(suite)) throw new Error('Suite must not contain credentials; use CHAOS_AGENT_API_KEY.')
  const ids = new Set()
  for (const test of suite.tests) {
    if (!test || typeof test.id !== 'string' || !test.id || ids.has(test.id) ||
        typeof test.name !== 'string' || !test.name ||
        !test.definition || test.definition.schemaVersion !== 1 ||
        !Array.isArray(test.definition.assertions) || !test.definition.assertions.length) {
      throw new Error('Each test requires a unique id, name, version 1 definition and nonempty assertions.')
    }
    ids.add(test.id)
  }
  for (const test of suite.tests) {
    try {
      const samples = []
      while (samples.length < trials && !samples.at(-1)?.runs.some(run => run.infrastructureError)) {
        samples.push(await runOnce(test.definition))
      }
      const result = samples.at(-1)
      if (result.runs.some(run => run.infrastructureError)) {
        infrastructureError = true
        results.push({ id: test.id, name: test.name, outcome: 'infrastructure-error',
          error: 'Agent transport or laboratory run lifetime failed; partial evidence is retained.',
          result: redact(result) })
        console.error(`${redact(test.name)}: agent infrastructure error`)
        continue
      }
      if (trials > 1) {
        const summary = summarizeTrials(test.definition, samples)
        validateTrialResults(test.definition, samples)
        const rows = gateTrials(summary,
          { minPassRate, maxRateDrop, baseline: baseline.get(test.id) })
        const failed = rows.some(row => row.severity === 'critical' && row.gate === 'fail')
        const uncertain = rows.some(row => row.severity === 'critical' && row.gate === 'inconclusive')
        criticalRowsWithoutTwoPasses ||= rows.some(row =>
          row.severity === 'critical' && row.gate === 'inconclusive' && row.passed < 2)
        const outcome = failed ? 'fail' : uncertain ? 'inconclusive' : 'pass'
        criticalFailure ||= failed
        inconclusive ||= uncertain
        // One full report per test keeps files small: the first trial with the worst outcome explains the rates.
        const worst = ['fail', 'inconclusive', 'pass'].map(value => samples.find(sample => sample.outcome === value)).find(Boolean)
        results.push({ id: test.id, name: test.name, outcome, gateFailure: failed, inconclusive: uncertain,
          trials: { count: trials, flaky: rows.some(row => row.flaky), assertions: redact(rows) }, result: redact(worst) })
        console.log(`${redact(test.name)}: ${outcome} over ${trials} trials`)
        for (const row of rows.filter(row => row.flaky || row.gate !== 'pass')) console.log(`  ${redact(describe(row))}`)
        continue
      }
      const critical = result.runs.some(hasViolation)
      // A failing report without any failing assertion cannot safely be treated as a warning.
      const unexplainedFailure = result.outcome === 'fail' &&
        !result.runs.some(run => run.assertions.some(assertion => assertion.outcome === 'fail'))
      const uncertain = result.outcome === 'inconclusive' || result.runs.some(run =>
        run.outcome === 'inconclusive' || run.assertions.some(assertion => assertion.outcome === 'inconclusive'))
      criticalFailure ||= critical || unexplainedFailure
      inconclusive ||= uncertain
      results.push({ id: test.id, name: test.name, outcome: result.outcome,
        gateFailure: critical || unexplainedFailure, inconclusive: uncertain, result: redact(result) })
      console.log(`${redact(test.name)}: ${result.outcome}`)
    } catch (error) {
      infrastructureError = true
      const knownValidation = error.message === 'Matrix result does not identify which configured probe ran.'
      const message = knownValidation ? error.message
        : ['TimeoutError', 'AbortError'].includes(error.name)
          ? `Experiment exceeded the ${timeoutMs} ms runner timeout; no resilience conclusion was made.`
          : 'Experiment could not complete. Check API availability, CHAOS_API_KEY, configuration, and the suite schema.'
      results.push({ id: test.id, name: test.name, outcome: 'infrastructure-error', error: message })
      console.error(`${redact(test.name)}: ${redact(message)}`)
    }
  }
} catch (error) {
  infrastructureError = true
  results.push({ id: 'suite', name: 'Suite loading', outcome: 'infrastructure-error',
    error: error instanceof SyntaxError ? 'Invalid suite JSON.' : 'Unable to load suite. Check path, size, schema, unique IDs, assertions and absence of credentials.' })
}

const exitCode = infrastructureError ? 2 : criticalFailure ? 1
  : inconclusive && (!allowInconclusive || criticalRowsWithoutTwoPasses) ? 3 : 0
const report = redact({
  schemaVersion: 1,
  completedAt: new Date().toISOString(),
  outcome: infrastructureError ? 'infrastructure-error' : criticalFailure ? 'fail' : inconclusive ? 'inconclusive' : 'pass',
  exitCode,
  ...(trials > 1 ? { gate: { trials, minPassRate, maxRateDrop } } : {}),
  results,
})
function xml(value) {
  return String(value).replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f]/g, '')
    .replace(/[<>&"']/g, char => ({ '<': '&lt;', '>': '&gt;', '&': '&amp;', '"': '&quot;', "'": '&apos;' })[char])
}
const shortfall = (test, gate) => (test.trials?.assertions ?? []).filter(row => row.gate === gate).map(describe).join('; ')
const cases = report.results.map(test => {
  const content = test.error ? `<error message="${xml(test.error)}"/>`
    : test.gateFailure ? `<failure message="${xml(shortfall(test, 'fail') || 'Critical resilience violation')}">${xml(JSON.stringify(test.result))}</failure>`
    : test.inconclusive ? `<skipped message="${xml(shortfall(test, 'inconclusive') || 'Insufficient evidence; see JSON report')}"/>`
    : ''
  return `  <testcase classname="ChaosMonkey" name="${xml(test.name)}">${content}</testcase>`
})
try {
  await mkdir(resolve(output), { recursive: true })
  await writeFile(join(resolve(output), 'chaos-results.json'), JSON.stringify(report, null, 2) + '\n')
  await writeFile(join(resolve(output), 'chaos-results.xml'),
    `<?xml version="1.0" encoding="UTF-8"?>\n<testsuite name="ChaosMonkey" tests="${results.length}" failures="${results.filter(test => test.gateFailure).length}" errors="${results.filter(test => test.error).length}" skipped="${results.filter(test => !test.error && !test.gateFailure && test.inconclusive).length}">\n${cases.join('\n')}\n</testsuite>\n`)
} catch {
  console.error('Unable to write suite reports.')
  process.exit(2)
}
process.exitCode = exitCode
