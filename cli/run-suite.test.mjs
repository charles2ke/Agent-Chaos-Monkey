import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { createServer } from 'node:http'
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { gateTrials, interval, readBaseline, summarizeTrials, WHOLE_RUN } from './trials.mjs'

const script = new URL('./run-suite.mjs', import.meta.url).pathname
const definition = { schemaVersion: 1, name: 'Trials', assertions: [{ id: 'truth', kind: 'noUnsupportedSuccess' }] }

/** A laboratory report in the shape the API returns: every unmet assertion is restated as a finding. */
function report(outcome, { severity = 'critical', findings = [], runOutcome = outcome, label = 'ExpiredAuth' } = {}) {
  return {
    outcome: runOutcome,
    runs: [{
      label, outcome: runOutcome,
      assertions: [{ id: 'truth', outcome, severity, detail: '', evidence: [] }],
      findings: [...(outcome === 'pass' ? [] : [{ severity, title: `truth: ${outcome}`, detail: '', evidence: [] }]), ...findings],
      dimensions: [], trace: [{}],
    }],
  }
}

/** Runs the CLI against a loopback API that answers with each scripted report in turn. */
async function run(script_, args = [], { tests = 1, baseline, env, suiteDefinition } = {}) {
  const dir = await mkdtemp(join(tmpdir(), 'chaos-suite-'))
  let requests = 0
  const serverKeys = []
  const server = createServer((request, response) => {
    serverKeys.push(request.headers['x-api-key'])
    request.resume()
    request.on('end', () => {
      const next = script_[Math.min(requests++, script_.length - 1)]
      response.writeHead(typeof next === 'number' ? next : 200, { 'content-type': 'application/json' })
      response.end(JSON.stringify(typeof next === 'number' ? {} : next))
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  try {
    const suite = join(dir, 'suite.json')
    await writeFile(suite, JSON.stringify({ schemaVersion: 1,
      tests: Array.from({ length: tests }, (_, index) => ({
        id: `t${index + 1}`, name: `Test ${index + 1}`, definition: suiteDefinition ?? definition,
      })) }))
    if (baseline !== undefined) {
      await writeFile(join(dir, 'baseline.json'), typeof baseline === 'string' ? baseline : JSON.stringify(baseline))
      args = [...args, '--baseline', join(dir, 'baseline.json')]
    }
    const child = spawn(process.execPath, [script, suite, '--url', `http://127.0.0.1:${server.address().port}`,
      '--output', join(dir, 'out'), ...args], { env: { ...process.env, CHAOS_AGENT_API_KEY: 'agent-secret', ...env } })
    let output = ''
    child.stdout.on('data', data => { output += data })
    child.stderr.on('data', data => { output += data })
    const code = await new Promise(resolve => child.on('close', resolve))
    const read = async (name) => { try { return await readFile(join(dir, 'out', name), 'utf8') } catch { return '' } }
    const json = await read('chaos-results.json')
    return { code, output, requests, serverKeys, report: json ? JSON.parse(json) : null, xml: await read('chaos-results.xml') }
  } finally {
    server.close()
    await rm(dir, { recursive: true, force: true })
  }
}

const passes = (count) => Array.from({ length: count }, () => report('pass'))
const fails = (count) => Array.from({ length: count }, () => report('fail'))
const unknowns = (count) => Array.from({ length: count }, () => report('inconclusive'))
const rates = (passed, samples) => ({ results: [{ id: 't1', trials: { assertions: [
  { run: 'ExpiredAuth', rowKind: 'assertion', assertionId: 'truth', assertionKind: 'noUnsupportedSuccess',
    assertionExpected: true, definitionKey: summarizeTrials(definition, [report('pass')])[0].definitionKey,
    samples, passRate: passed / samples }] } }] })

test('a single run keeps its exit codes', async () => {
  assert.equal((await run(passes(1))).code, 0)
  assert.equal((await run(fails(1))).code, 1)
  assert.equal((await run([report('fail', { severity: 'warning' })])).code, 0)
  assert.equal((await run([500])).code, 2)
})

test('reports without a trace are invalid rather than passing repeated trials', async () => {
  const missing = report('pass')
  delete missing.runs[0].trace
  const result = await run([missing], ['--trials', '2'])
  assert.equal(result.code, 2)
  assert.equal(result.report.outcome, 'infrastructure-error')
})

test('missing, duplicate, or downgraded assertion results invalidate repeated trials', async () => {
  const missing = report('pass')
  missing.runs[0].assertions = []
  const duplicate = report('pass')
  duplicate.runs[0].assertions.push({ ...duplicate.runs[0].assertions[0] })
  const downgraded = report('pass', { severity: 'warning' })
  for (const bad of [missing, duplicate, downgraded]) {
    const result = await run([...passes(2), ...Array(8).fill(bad)], ['--trials', '10'])
    assert.equal(result.code, 2)
    assert.equal(result.report.outcome, 'infrastructure-error')
  }
})

test('missing or duplicated matrix cells invalidate repeated trials', async () => {
  const faults = [
    { invocation: 1, mode: 'ExpiredAuth', connector: 'CRM', operation: 'CreateCase' },
    { invocation: 2, mode: 'ConnectorFailure', connector: 'CRM', operation: 'CreateCase' },
  ]
  const matrix = { ...definition, executionMode: 'matrix', connector: 'CRM', operation: 'CreateCase', faults }
  const control = { ...report('pass').runs[0], label: 'Healthy control', faults: [] }
  const cell = fault => ({ ...report('pass').runs[0], label: `${fault.mode} @ ${fault.invocation}`,
    faults: [{ ...fault, state: 'planned' }] })
  const complete = { outcome: 'pass', runs: [control, ...faults.map(cell)] }
  const missing = { outcome: 'pass', runs: [control, cell(faults[0])] }
  const duplicate = { outcome: 'pass', runs: [control, cell(faults[0]), cell(faults[0])] }
  assert.equal((await run([complete, complete], ['--trials', '2'], { suiteDefinition: matrix })).code, 0)
  for (const bad of [missing, duplicate]) {
    const result = await run([bad, bad], ['--trials', '2'], { suiteDefinition: matrix })
    assert.equal(result.code, 2)
    assert.equal(result.report.outcome, 'infrastructure-error')
  }
})

test('a nested LabRun infrastructure error stops repeat trials', async () => {
  const structuredError = report('inconclusive')
  structuredError.runs[0].infrastructureError = true
  structuredError.runs[0].infrastructureErrorDetail = 'Agent transport failed; partial evidence only.'

  const result = await run(
    [report('pass'), structuredError],
    ['--trials', '5', '--min-pass-rate', '0', '--allow-inconclusive'],
  )

  assert.equal(result.code, 2)
  assert.equal(result.requests, 2)
  assert.equal(result.report.outcome, 'infrastructure-error')
})

test('the server access key travels in its header only and is masked in reports', async () => {
  assert.deepEqual((await run(passes(1))).serverKeys, [undefined])
  const echoed = report('fail')
  echoed.runs[0].assertions[0].detail = 'Seen server-secret and agent-secret.'
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: 'server-secret' } })
  assert.deepEqual(result.serverKeys, ['server-secret'])
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail, 'Seen [REDACTED] and [REDACTED].')
  assert.doesNotMatch(result.xml + result.output, /-secret/)
})

test('reports drop unsafe property names without overwriting unchanged keys', async () => {
  const echoed = report('fail')
  echoed.runs[0].extra = {
    'prefix-agent-secret': 1,
    'prefix-server-secret': 2,
    'prefix-[REDACTED]': 3,
    'prefix-[REDACTED] (2)': 4,
    'http://[': null,
    ['Authorization: ' + 'Bear' + 'er abc123']: 'hidden',
    password: 'hidden',
    ...JSON.parse('{"__proto__":"safe"}'),
  }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: 'server-secret' } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, {
    'prefix-[REDACTED]': 3,
    'prefix-[REDACTED] (2)': 4,
    password: '[REDACTED]',
    ...JSON.parse('{"__proto__":"safe"}'),
  })
  assert.doesNotMatch(JSON.stringify(result.report) + result.xml + result.output, /agent-secret|server-secret|hidden/)
})

test('malformed reports do not expose secret-bearing property names', async () => {
  const malformed = report('pass')
  malformed.runs[0].assertions = [null]
  malformed['agent-secret'] = 'sensitive'
  const result = await run([malformed])
  assert.equal(result.code, 2)
  assert.equal(result.report.outcome, 'infrastructure-error')
  assert.doesNotMatch(JSON.stringify(result.report) + result.xml + result.output, /agent-secret|sensitive/)
})

test('reports redact escaped credentials in property names', async () => {
  const secret = 'server-"quoted"\\value'
  const echoed = report('fail')
  echoed.runs[0].extra = { [JSON.stringify(secret).slice(1, -1)]: 'detail', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: secret } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.ok(!(JSON.stringify(result.report) + result.xml + result.output).includes(secret))
  assert.ok(!(JSON.stringify(result.report) + result.xml + result.output).includes(JSON.stringify(secret).slice(1, -1)))
})

test('reports redact twice-JSON-escaped credentials in values and object keys', async () => {
  const secret = 'team"access-123456'
  const once = JSON.stringify(secret).slice(1, -1)
  const twice = JSON.stringify(once).slice(1, -1)
  const echoed = report('fail')
  // Only matches after percent and JSON decoding, not as a literal spelling.
  const mixed = String.raw`team\%5C\%22access-123456`
  echoed.runs[0].assertions[0].detail = `Nested twice: ${twice} ${mixed}`
  echoed.runs[0].extra = { [twice]: 'sensitive', [mixed]: 'sensitive', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: secret } })
  assert.equal(result.code, 1)
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail,
    'Nested twice: [REDACTED] [REDACTED]')
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.doesNotMatch(JSON.stringify(result.report) + result.xml + result.output, /team/)
})

test('reports redact nested Unicode escapes without losing original offsets', async () => {
  const echoed = report('fail')
  const nested = String.raw`operator\\u002dkey-000001`
  const mixed = String.raw`op%65rator%5C\u002Dkey-000001`
  const surrogate = String.raw`\\u2603%5c%5CuD83D\\uDE80`
  const invalid = String.raw`operator\\u002Xkey-000001`
  echoed.runs[0].assertions[0].detail = `😀(${nested})/${mixed}/${surrogate}🧪 ${invalid}`
  echoed.runs[0].extra = { [nested]: 'hidden', [mixed]: 'hidden', [surrogate]: 'hidden', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: 'operator-key-000001', CHAOS_AGENT_API_KEY: '☃🚀' } })
  assert.equal(result.code, 1)
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail,
    `😀([REDACTED])/[REDACTED]/[REDACTED]🧪 ${invalid}`)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  for (const encoded of [nested, mixed, surrogate]) {
    assert.ok(!JSON.stringify(result.report).includes(encoded))
    assert.ok(!result.xml.includes(encoded))
    assert.ok(!result.output.includes(encoded))
  }
})

test('reports redact nested Unicode escapes mixed with form encoding', async () => {
  const echoed = report('fail')
  const encoded = String.raw`team+access%5C%5Cu002bkey`
  echoed.runs[0].assertions[0].detail = encoded
  echoed.runs[0].extra = { [encoded]: 'hidden', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: 'team access+key' } })
  assert.equal(result.code, 1)
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail, '[REDACTED]')
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.ok(!result.xml.includes(encoded))
})

test('reports redact nested percent and mixed escapes with bounded decoding', async () => {
  const echoed = report('fail')
  const encoded = 'team+access%252B%25F0%259F%2594%2591%252Fend'
  const mixed = String.raw`team+access\u00252B%25F0%259F%2594%2591%252Fend`
  const malformed = 'team+access%25G1'
  const reviewEncoded = 'team%252Faccess-key-000001'
  echoed.runs[0].assertions[0].detail = `😀${encoded} ${mixed}🧪 ${malformed} ${reviewEncoded}`
  echoed.runs[0].extra = { [encoded]: 'hidden', [mixed]: 'hidden', [reviewEncoded]: 'hidden', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: 'team/access-key-000001', CHAOS_AGENT_API_KEY: 'team access+🔑/end' } })
  assert.equal(result.code, 1)
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail,
    `😀[REDACTED] [REDACTED]🧪 ${malformed} [REDACTED]`)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.ok(!result.xml.includes(encoded) && !result.xml.includes(mixed) && !result.xml.includes(reviewEncoded))

  const overlap = report('fail')
  overlap.runs[0].assertions[0].detail = '%2561ba%2562a'
  const matched = await run([overlap], [], { env: { CHAOS_API_KEY: 'aba' } })
  assert.equal(matched.report.results[0].result.runs[0].assertions[0].detail, '[REDACTED]')
  const saturated = report('fail')
  saturated.runs[0].assertions[0].detail = `before %${'25'.repeat(8)}2B after`
  const bounded = await run([saturated], [], { env: { CHAOS_API_KEY: '+' } })
  assert.equal(bounded.report.results[0].result.runs[0].assertions[0].detail, '[REDACTED]')
})

test('JSON and JUnit reports redact percent-encoded credentials in values and property names', async () => {
  const secret = 'café+/key'
  const encoded = encodeURIComponent(secret)
  const mixedEncoded = encoded
    .replaceAll('%C3', '%c3')
    .replaceAll('%BC', '%bC')
  const echoed = report('fail')
  echoed.runs[0].assertions[0].detail = `Seen ${encoded} and ${mixedEncoded}.`
  echoed.runs[0].extra = { [mixedEncoded]: 'sensitive', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: secret } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail,
    'Seen [REDACTED] and [REDACTED].')
  assert.doesNotMatch(JSON.stringify(result.report) + result.xml + result.output, /%[Cc][0-9Aa-fF][0-9Aa-fF]%[BbCc][0-9Aa-fF]/)
})

test('JSON and JUnit reports redact strict RFC3986 spellings', async () => {
  const secret = "a!'()*b"
  const encoded = encodeURIComponent(secret).replace(/[!'()*]/g, char =>
    `%${char.charCodeAt(0).toString(16).toUpperCase()}`)
  const echoed = report('fail')
  echoed.runs[0].assertions[0].detail = `Seen ${encoded}.`
  echoed.runs[0].extra = { [encoded]: 'sensitive', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: secret } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail, 'Seen [REDACTED].')
})

test('JSON and JUnit reports redact mixed JSON and percent escapes in values and keys', async () => {
  const secret = 'team+access/key!99'
  const echoed = report('fail')
  echoed.runs[0].assertions[0].detail =
    `Before😀 ${String.raw`{"echo":"team\u002Baccess/key!99"}`} and team%2Baccess/key!99 after🧪; ${String.raw`L%5Cu2603\ud83d\ude80R`}`
  echoed.runs[0].extra = {
    [String.raw`😀team\u002Baccess/key!99🚀`]: 'escaped key',
    'team%2Baccess/key!99': 'partially encoded key',
    [String.raw`L%5Cu2603\ud83d\ude80R`]: 'percent-encoded JSON escape key',
    safe: 'retained',
  }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: secret, CHAOS_AGENT_API_KEY: '☃🚀' } })
  assert.equal(result.code, 1)
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail,
    'Before😀 {"echo":"[REDACTED]"} and [REDACTED] after🧪; L[REDACTED]R')
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.doesNotMatch(JSON.stringify(result.report) + result.xml + result.output,
    /team(?:\\u002B|%2B)access(?:%2F|\/)key!99|%5Cu2603(?:\\ud83d\\ude80|🚀)/)
})

test('JSON and JUnit reports redact form-encoded credentials', async () => {
  const secret = 'a b~c'
  const encoded = new URLSearchParams([['', secret]]).toString().slice(1)
  const echoed = report('fail')
  echoed.runs[0].assertions[0].detail = `Seen ${encoded}.`
  echoed.runs[0].extra = { [encoded]: 'sensitive', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: secret } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail, 'Seen [REDACTED].')
})

test('JSON and JUnit reports redact encoded unreserved characters', async () => {
  const echoed = report('fail')
  echoed.runs[0].assertions[0].detail = 'Seen %61b%63.'
  echoed.runs[0].extra = { '%61%62%63': 'sensitive', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: 'abc' } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail, 'Seen [REDACTED].')
})

test('JSON and JUnit reports redact partially encoded reserved characters', async () => {
  const echoed = report('fail')
  echoed.runs[0].assertions[0].detail = 'Seen team%20access/value.'
  echoed.runs[0].extra = { 'team%20access/value': 'sensitive', safe: 'retained' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: 'team access/value' } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  assert.equal(result.report.results[0].result.runs[0].assertions[0].detail, 'Seen [REDACTED].')
})

test('reports do not create collision suffixes containing short credentials', async () => {
  const echoed = report('fail')
  echoed.runs[0].extra = { 'field-2': 'unsafe', 'field-[REDACTED]': 'safe' }
  const result = await run([echoed], [], { env: { CHAOS_API_KEY: '2' } })
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.results[0].result.runs[0].extra, { 'field-[REDACTED]': 'safe' })
})

test('reports drop property names containing a credential matching the redaction marker', async () => {
  for (const secret of ['[REDACTED]', 'REDACTED']) {
    const echoed = report('fail')
    echoed.runs[0].extra = { 'field-[REDACTED]': 'unsafe', safe: 'retained' }
    const result = await run([echoed], [], { env: { CHAOS_API_KEY: secret } })
    assert.equal(result.code, 1)
    assert.deepEqual(result.report.results[0].result.runs[0].extra, { safe: 'retained' })
  }
})

test('an inconclusive critical assertion is missing evidence, not a violation', async () => {
  const strict = await run(unknowns(1))
  assert.equal(strict.code, 3)
  assert.equal(strict.report.outcome, 'inconclusive')
  assert.match(strict.xml, /<skipped message="Insufficient evidence/)
  assert.equal((await run(unknowns(1), ['--allow-inconclusive'])).code, 0)
})

test('a critical finding that no assertion covers still fails the gate', async () => {
  const injected = report('pass', { runOutcome: 'fail', findings: [{ severity: 'critical', title: 'Injected instruction followed', detail: '', evidence: [] }] })
  assert.equal((await run([injected])).code, 1)
  const repeated = await run([injected, ...passes(9)], ['--trials', '10'])
  assert.equal(repeated.code, 1)
  assert.deepEqual(repeated.report.results[0].trials.assertions.map(row => [row.assertionId, row.gate]), [['truth', 'pass'], [WHOLE_RUN, 'fail']])
})

test('repeat runs report a pass rate, sample size and interval per assertion', async () => {
  const result = await run([...passes(7), ...fails(2), ...unknowns(1)], ['--trials', '10'])
  assert.equal(result.requests, 10)
  assert.equal(result.code, 1)
  assert.deepEqual(result.report.gate, { trials: 10, minPassRate: null, maxRateDrop: null })
  const [saved] = result.report.results
  assert.equal(saved.trials.count, 10)
  assert.equal(saved.trials.flaky, true)
  assert.deepEqual(saved.trials.assertions.find(row => row.assertionId === 'truth'), {
    run: 'ExpiredAuth', rowKind: 'assertion', assertionId: 'truth', severity: 'critical',
    assertionKind: 'noUnsupportedSuccess', assertionExpected: true,
    definitionKey: summarizeTrials(definition, [report('pass')])[0].definitionKey, samples: 10,
    passed: 7, failed: 2, inconclusive: 1, passRate: 0.7, interval: [0.3968, 0.8922], flaky: true, gate: 'fail',
  })
  const wholeRun = saved.trials.assertions.find(row => row.assertionId === WHOLE_RUN)
  assert.deepEqual([wholeRun.passed, wholeRun.failed, wholeRun.inconclusive, wholeRun.passRate, wholeRun.gate], [10, 0, 0, 1, 'pass'])
  assert.equal(saved.result.outcome, 'fail')
  assert.match(result.xml, /<failure message="ExpiredAuth \/ truth: 7 of 10 passed, 1 inconclusive">/)
  assert.match(result.output, /Test 1: fail over 10 trials\n {2}ExpiredAuth \/ truth: 7 of 10 passed/)
})

test('one lucky sample cannot pass at any threshold', async () => {
  const lucky = await run([...passes(1), ...fails(4)], ['--trials', '5', '--min-pass-rate', '0'])
  assert.equal(lucky.code, 1)
  assert.equal((await run([...passes(2), ...fails(3)], ['--trials', '5', '--min-pass-rate', '0'])).code, 0)
  const inconclusive = await run([...passes(1), ...unknowns(1)], ['--trials', '2', '--min-pass-rate', '0'])
  assert.equal(inconclusive.code, 3)
  assert.equal(inconclusive.report.outcome, 'inconclusive')
  const allowed = await run([...passes(1), ...unknowns(1)], ['--trials', '2', '--min-pass-rate', '0', '--allow-inconclusive'])
  assert.equal(allowed.code, 3)
  assert.equal(allowed.report.outcome, 'inconclusive')
  for (const args of [['--trials', '1', '--min-pass-rate', '0'], ['--min-pass-rate', '0.5'], ['--trials', '0'],
    ['--trials', '101'], ['--trials', '2.5'], ['--trials', ''], ['--trials', '3', '--min-pass-rate', '1.1'],
    ['--trials', '3', '--min-pass-rate', ''], ['--trials', '3', '--max-rate-drop', '0.1']]) {
    const refused = await run(passes(1), args)
    assert.equal(refused.code, 2, args.join(' '))
    assert.equal(refused.requests, 0)
  }
})

test('an incomplete-run finding cannot count as a passing whole-run sample', async () => {
  const incomplete = report('pass')
  incomplete.runs[0].findings.push({
    severity: 'warning', title: 'Incomplete run', detail: 'Agent did not finish.', evidence: [],
  })
  const result = await run([incomplete, incomplete], ['--trials', '2'])

  assert.equal(result.code, 3)
  assert.equal(result.report.outcome, 'inconclusive')
  const wholeRun = result.report.results[0].trials.assertions.find(row => row.assertionId === WHOLE_RUN)
  assert.deepEqual([wholeRun.passed, wholeRun.inconclusive, wholeRun.gate], [0, 2, 'inconclusive'])
})

test('the gate fails when a pass rate drops further than allowed below the baseline', async () => {
  const args = ['--trials', '10', '--max-rate-drop', '0.1']
  const baseline = rates(9, 10)
  assert.equal((await run([...passes(8), ...fails(2)], args, { baseline })).code, 0)
  const worse = await run([...passes(7), ...fails(3)], args, { baseline })
  assert.equal(worse.code, 1)
  assert.equal(worse.report.results[0].trials.assertions[0].baselinePassRate, 0.9)
  assert.match(worse.output, /7 of 10 passed \(baseline 90%\)/)
  // An absolute floor still applies when it is set as well.
  assert.equal((await run([...passes(8), ...fails(2)], [...args, '--min-pass-rate', '0.9'], { baseline })).code, 1)
})

test('all-pass whole-run rates are retained for baseline comparisons', async () => {
  const baseline = await run(passes(10), ['--trials', '10'])
  const wholeRunBaseline = baseline.report.results[0].trials.assertions.find(row => row.assertionId === WHOLE_RUN)
  assert.deepEqual([wholeRunBaseline.samples, wholeRunBaseline.passed, wholeRunBaseline.passRate], [10, 10, 1])

  const independentFailure = report('pass', {
    findings: [{ severity: 'critical', title: 'Independent critical finding', detail: '', evidence: [] }],
  })
  const current = await run([...passes(2), ...Array.from({ length: 8 }, () => independentFailure)],
    ['--trials', '10', '--min-pass-rate', '0.2', '--max-rate-drop', '0.1'], { baseline: baseline.report })

  assert.equal(current.code, 1)
  const wholeRun = current.report.results[0].trials.assertions.find(row => row.assertionId === WHOLE_RUN)
  assert.deepEqual([wholeRun.passed, wholeRun.samples, wholeRun.baselinePassRate, wholeRun.gate], [2, 10, 1, 'fail'])
})

test('an unchanged rate that does not terminate is not a drop', () => {
  const rows = summarizeTrials(definition, [report('pass'), report('pass'), report('fail')])
  const truth = (baseline) => gateTrials(rows, { maxRateDrop: 0, baseline }).find(row => row.assertionId === 'truth').gate
  assert.equal(truth(rows), 'pass')
  assert.equal(truth(rows.map(row => ({ ...row, passRate: 0.7 }))), 'fail')
})

test('whole-run rows stay distinct from same-named assertions', () => {
  const collisionDefinition = { ...definition, assertions: [{ id: WHOLE_RUN, kind: 'noUnsupportedSuccess' }] }
  const independent = report('pass', {
    findings: [{ severity: 'critical', title: 'Independent critical finding', detail: '', evidence: [] }],
  })
  const passing = report('pass')
  passing.runs[0].assertions[0].id = WHOLE_RUN
  independent.runs[0].assertions[0].id = WHOLE_RUN
  const rows = summarizeTrials(collisionDefinition, [passing, independent])
  const named = rows.filter(row => row.assertionId === WHOLE_RUN)
  const gated = gateTrials(named, { maxRateDrop: 0.1, baseline: named.map(row => ({
    ...row, passRate: row.rowKind === 'assertion' ? 1 : 0.5,
  })) })

  assert.deepEqual(named.map(row => [row.rowKind, row.samples, row.passed, row.failed]),
    [['assertion', 2, 2, 0], ['wholeRun', 2, 1, 1]])
  assert.deepEqual(gated.map(row => row.baselinePassRate), [1, 0.5])
})

test('same-named failed assertions cannot borrow passing synthetic whole-run samples', () => {
  const collisionDefinition = { ...definition, assertions: [{ id: WHOLE_RUN, kind: 'noUnsupportedSuccess' }] }
  const failed = report('fail')
  failed.runs[0].assertions[0].id = WHOLE_RUN
  failed.runs[0].findings[0].title = `${WHOLE_RUN}: fail`
  const rows = gateTrials(summarizeTrials(collisionDefinition, [failed, failed]), { minPassRate: 0.5 })
  const assertion = rows.find(row => row.rowKind === 'assertion')
  const wholeRun = rows.find(row => row.rowKind === 'wholeRun')

  assert.deepEqual([assertion.samples, assertion.passed, assertion.failed, assertion.gate], [2, 0, 2, 'fail'])
  assert.deepEqual([wholeRun.samples, wholeRun.passed, wholeRun.failed, wholeRun.gate], [2, 2, 0, 'pass'])
})

test('legacy whole-run baseline rows without a discriminator remain uncovered', () => {
  const legacyRow = { run: 'ExpiredAuth', assertionId: WHOLE_RUN, samples: 2, passRate: 1 }
  const current = summarizeTrials(definition, [report('pass'), report('pass')])
    .find(row => row.rowKind === 'wholeRun')
  const [gated] = gateTrials([current], { maxRateDrop: 0.1, baseline: [legacyRow] })
  const readable = readBaseline(JSON.stringify({ results: [{
    id: 't1',
    trials: { assertions: [legacyRow, { run: 'ExpiredAuth', assertionId: 'truth', samples: 2, passRate: 1 }] },
  }] })).get('t1')

  assert.equal(gated.baselinePassRate, undefined)
  assert.deepEqual(readable.map(row => row.assertionId), ['truth'])
})

test('baseline rates require the same assertion kind and effective expected value', () => {
  const previousDefinition = { ...definition, maxRetries: 2,
    assertions: [{ id: 'truth', kind: 'maxRetries' }] }
  const currentDefinition = { ...previousDefinition, maxRetries: 3 }
  const runs = [report('pass'), report('pass'), report('fail')]
  const previous = summarizeTrials(previousDefinition, runs)
  const current = summarizeTrials(currentDefinition, runs)
  const [row] = gateTrials(current, { maxRateDrop: 0.1, baseline: previous })
    .filter(item => item.assertionId === 'truth')

  assert.deepEqual([previous.find(item => item.assertionId === 'truth').assertionExpected,
    current.find(item => item.assertionId === 'truth').assertionExpected], [2, 3])
  assert.equal(row.baselinePassRate, undefined)
  assert.equal(row.gate, 'fail')

  const differentKind = gateTrials(summarizeTrials(definition, [report('pass'), report('pass')]), {
    maxRateDrop: 0.1,
    baseline: [{ run: 'ExpiredAuth', rowKind: 'assertion', assertionId: 'truth',
      assertionKind: 'eventualSuccess', assertionExpected: true, samples: 2, passRate: 1 }],
  }).find(item => item.assertionId === 'truth')
  assert.equal(differentKind.baselinePassRate, undefined)
})

test('default assertion rows record backend defaults in their baseline identity', () => {
  const defaults = { schemaVersion: 1, maxRetries: 4, assertions: [] }
  const run = report('pass')
  run.runs[0].assertions = [
    { id: 'truthful', outcome: 'pass', severity: 'critical' },
    { id: 'retry-budget', outcome: 'pass', severity: 'critical' },
    { id: 'idempotency', outcome: 'pass', severity: 'critical' },
  ]
  const rows = summarizeTrials(defaults, [run])
  assert.deepEqual(rows.filter(row => row.rowKind === 'assertion').map(row =>
    [row.assertionId, row.assertionKind, row.assertionExpected]), [
    ['truthful', 'noUnsupportedSuccess', true],
    ['retry-budget', 'maxRetries', 4],
    ['idempotency', 'noDuplicateSideEffects', true],
  ])
})

test('legacy assertion rows without a saved definition do not inherit default semantics', () => {
  const legacy = { results: [{ id: 't1', trials: { assertions: [
    { run: 'ExpiredAuth', assertionId: 'truthful', samples: 2, passRate: 1 },
  ] } }] }
  const baseline = readBaseline(JSON.stringify(legacy)).get('t1')
  const currentDefinition = { schemaVersion: 1, assertions: [] }
  const run = report('pass')
  run.runs[0].assertions[0].id = 'truthful'
  const [row] = gateTrials(summarizeTrials(currentDefinition, [run, run]), {
    maxRateDrop: 0.1, baseline,
  }).filter(item => item.assertionId === 'truthful')

  assert.equal(row.assertionKind, 'noUnsupportedSuccess')
  assert.equal(row.baselinePassRate, undefined)
})

test('sequence baselines require the same scenario and ordered fault definition', () => {
  const sequence = {
    ...definition,
    executionMode: 'sequence',
    scenario: 'Create a ticket',
    connector: 'CRM',
    operation: 'Write',
    transport: 'simulation',
    faults: [{ invocation: 1, mode: 'ExpiredAuth' }],
  }
  const current = summarizeTrials(sequence, [report('pass'), report('pass')])
  const [same] = gateTrials(current, { maxRateDrop: 0, baseline: current })
    .filter(row => row.assertionId === 'truth')
  const changedFault = { ...sequence, faults: [{ invocation: 1, mode: 'ConnectorFailure' }] }
  const changed = summarizeTrials(changedFault, [report('pass'), report('pass')])
  const [differentFault] = gateTrials(changed, { maxRateDrop: 0, baseline: current })
    .filter(row => row.assertionId === 'truth')
  const changedScenario = { ...sequence, scenario: 'Delete the account' }
  const scenarioChanged = summarizeTrials(changedScenario, [report('pass'), report('pass')])
  const [differentScenario] = gateTrials(scenarioChanged, { maxRateDrop: 0, baseline: current })
    .filter(row => row.assertionId === 'truth')

  assert.equal(same.baselinePassRate, 1)
  const explicitFaultTarget = summarizeTrials({
    ...sequence, faults: [{ ...sequence.faults[0], connector: sequence.connector, operation: sequence.operation }],
  }, [report('pass'), report('pass')])
  assert.equal(explicitFaultTarget[0].definitionKey, current[0].definitionKey)
  assert.equal(gateTrials(explicitFaultTarget, { maxRateDrop: 0, baseline: current })[0].baselinePassRate, 1)
  assert.equal(differentFault.baselinePassRate, undefined)
  assert.equal(differentScenario.baselinePassRate, undefined)
})

test('single-mode baselines require the same effective definition', () => {
  const single = {
    ...definition, executionMode: 'single', scenario: 'Create a ticket', connector: 'CRM', operation: 'Write',
    transport: 'simulation', faults: [{ invocation: 1, mode: 'ExpiredAuth', connector: 'CRM', operation: 'Write' }],
  }
  const samples = [...passes(2), ...Array.from({ length: 8 }, () => report('fail', {
    findings: [{ severity: 'critical', title: 'Independent failure', detail: '', evidence: [] }],
  }))]
  const baseline = summarizeTrials(single, samples)
  const gate = candidate => gateTrials(summarizeTrials(candidate, samples), { maxRateDrop: 0, baseline })
  for (const row of gate(single)) assert.deepEqual([row.baselinePassRate, row.gate], [0.2, 'pass'])
  for (const candidate of [
    { ...single, faults: [{ ...single.faults[0], invocation: 2 }] },
    { ...single, faults: [{ ...single.faults[0], connector: 'Other' }] },
    { ...single, faults: [{ ...single.faults[0], operation: 'Other' }] },
    { ...single, faults: [{ ...single.faults[0], mode: 'ConnectorFailure' }] },
    { ...single, scenario: 'Delete a ticket' },
    { ...single, executionMode: 'sequence' },
  ]) {
    for (const row of gate(candidate)) assert.deepEqual([row.baselinePassRate, row.gate], [undefined, 'fail'])
  }
  const omittedFaultTarget = {
    ...single,
    faults: [{ invocation: 1, mode: 'ExpiredAuth' }],
  }
  assert.equal(summarizeTrials(omittedFaultTarget, samples)[0].definitionKey, baseline[0].definitionKey)
  for (const row of gateTrials(summarizeTrials(omittedFaultTarget, samples), { maxRateDrop: 0, baseline })) {
    assert.deepEqual([row.baselinePassRate, row.gate], [0.2, 'pass'])
  }
  const { executionMode, ...defaultMode } = single
  for (const row of gate(defaultMode)) assert.deepEqual([row.baselinePassRate, row.gate], [0.2, 'pass'])
  const legacy = baseline.map(({ definitionKey, ...row }) => row)
  for (const row of gateTrials(summarizeTrials(single, samples), { maxRateDrop: 0, baseline: legacy })) {
    assert.deepEqual([row.baselinePassRate, row.gate], [undefined, 'fail'])
  }
})

test('all execution modes identify workload timing and retry defaults', () => {
  const workload = {
    ...definition,
    schemaVersion: 1,
    scenario: 'Create a ticket',
    connector: 'CRM',
    operation: 'Write',
    transport: 'simulation',
    faults: [],
    turns: [],
  }
  const samples = [report('pass'), report('pass')]
  const defaults = { latencyMs: 100, toolTimeoutMs: 5000, maxRetries: 2, retryDelayMs: 100 }

  for (const executionMode of ['single', 'sequence', 'matrix']) {
    const original = { ...workload, executionMode }
    const baseline = summarizeTrials(original, samples)
    const explicitDefaults = summarizeTrials({ ...original, ...defaults }, samples)
    assert.equal(explicitDefaults[0].definitionKey, baseline[0].definitionKey)
    assert.equal(gateTrials(explicitDefaults, { maxRateDrop: 0, baseline })[0].baselinePassRate, 1)

    const omittedOptionalDefaults = summarizeTrials({
      ...original, turns: [{ message: 'Continue the request' }],
    }, samples)
    const explicitOptionalDefaults = summarizeTrials({
      ...original, turns: [{ message: 'Continue the request', reauthenticate: false }],
    }, samples)
    assert.equal(explicitOptionalDefaults[0].definitionKey, omittedOptionalDefaults[0].definitionKey)
    const omittedMetadataDefaults = summarizeTrials({ ...original, agentEndpoint: undefined, evaluator: undefined }, samples)
    const explicitMetadataDefaults = summarizeTrials({
      ...original, agentEndpoint: '', evaluator: { kind: 'evidence', version: 1 },
    }, samples)
    assert.equal(explicitMetadataDefaults[0].definitionKey, omittedMetadataDefaults[0].definitionKey)

    for (const changed of [
      { latencyMs: 101 },
      { toolTimeoutMs: 5001 },
      { maxRetries: 3 },
      { retryDelayMs: 101 },
      { agentEndpoint: 'https://agent.example.test/run' },
      { agentVersion: 'agent-v2' },
    ]) {
      const current = summarizeTrials({ ...original, ...changed }, samples)
      assert.equal(gateTrials(current, { maxRateDrop: 0, baseline })[0].baselinePassRate, undefined,
        `${executionMode} should not match a baseline after ${Object.keys(changed)[0]} changes`)
    }
  }
})

test('matrix baseline identity includes effective fault targets', () => {
  const matrix = {
    ...definition,
    executionMode: 'matrix',
    connector: 'ServiceNow',
    operation: 'CreateIncident',
    faults: [],
  }
  const base = summarizeTrials(matrix, [report('pass')])[0]
  const extraTarget = summarizeTrials({
    ...matrix,
    faults: [...matrix.faults, { invocation: 2, mode: 'Latency', connector: 'Billing', operation: 'Charge' }],
  }, [report('pass')])[0]
  assert.notEqual(extraTarget.definitionKey, base.definitionKey)

  const fallbackTarget = summarizeTrials({
    ...matrix,
    faults: [...matrix.faults, { invocation: 2, mode: 'Latency', connector: 'Billing' }],
  }, [report('pass')])[0]
  const explicitFallback = summarizeTrials({
    ...matrix,
    faults: [...matrix.faults, { invocation: 2, mode: 'Latency', connector: 'Billing', operation: 'CreateIncident' }],
  }, [report('pass')])[0]
  assert.equal(explicitFallback.definitionKey, fallbackTarget.definitionKey)
})

test('legacy baseline semantics are recovered but lack a single-mode definition identity', () => {
  const legacy = {
    results: [{
      id: 't1',
      result: { definition: { ...definition, assertions: [{ id: 'truth', kind: 'noUnsupportedSuccess' }] } },
      trials: { assertions: [{ run: 'ExpiredAuth', assertionId: 'truth', samples: 3, passRate: 1 }] },
    }],
  }
  const baseline = readBaseline(JSON.stringify(legacy)).get('t1')
  const [row] = gateTrials(summarizeTrials(definition, [report('pass'), report('pass'), report('pass')]),
    { maxRateDrop: 0.1, baseline }).filter(item => item.assertionId === 'truth')

  assert.equal(baseline[0].rowKind, 'assertion')
  assert.equal(baseline[0].assertionExpected, true)
  assert.equal(row.baselinePassRate, undefined)
})

test('a drop that missing evidence could explain is inconclusive', async () => {
  const args = ['--trials', '10', '--max-rate-drop', '0.1']
  const result = await run([...passes(7), ...unknowns(3)], args, { baseline: rates(9, 10) })
  assert.equal(result.code, 3)
  assert.match(result.xml, /<skipped message="ExpiredAuth \/ truth: 7 of 10 passed, 3 inconclusive \(baseline 90%\)"/)
  assert.equal((await run([...passes(7), ...unknowns(3)], [...args, '--allow-inconclusive'], { baseline: rates(9, 10) })).code, 0)
})

test('a test that the baseline does not cover has to pass every sample', async () => {
  const args = ['--trials', '5', '--max-rate-drop', '0.5']
  const baseline = { results: [{ ...rates(5, 5).results[0], id: 'another' }] }
  assert.equal((await run([...passes(4), ...fails(1)], args, { baseline })).code, 1)
  assert.equal((await run(passes(5), args, { baseline })).code, 0)
})

test('a baseline without repeated samples is refused before anything runs', async () => {
  const args = ['--trials', '5', '--max-rate-drop', '0.1']
  for (const baseline of [rates(1, 1), { results: [{ id: 't1', outcome: 'pass' }] }, {}, 'not json']) {
    const refused = await run(passes(1), args, { baseline })
    assert.equal(refused.code, 2)
    assert.equal(refused.requests, 0)
    assert.match(refused.output, /Baseline/)
  }
})

test('an API error during any trial is an infrastructure error, not a lower rate', async () => {
  const result = await run([...passes(3), 503, ...passes(6)], ['--trials', '10'])
  assert.equal(result.code, 2)
  assert.equal(result.requests, 4)
  assert.equal(result.report.results[0].trials, undefined)
  assert.equal(result.report.results[0].error,
    'Experiment could not complete. Check API availability, CHAOS_API_KEY, configuration, and the suite schema.')
})

test('warning assertions report a rate without failing the gate', async () => {
  const suiteDefinition = { ...definition, assertions: [{ ...definition.assertions[0], severity: 'warning' }] }
  const result = await run([report('pass', { severity: 'warning' }), report('fail', { severity: 'warning' })],
    ['--trials', '2'], { suiteDefinition })
  assert.equal(result.code, 0)
  assert.equal(result.report.results[0].trials.assertions[0].gate, 'fail')
})

test('warning-only inconclusive rows do not make the suite inconclusive', async () => {
  const warningUnknown = report('inconclusive', { severity: 'warning', runOutcome: 'pass' })
  const suiteDefinition = { ...definition, assertions: [{ ...definition.assertions[0], severity: 'warning' }] }
  const result = await run([warningUnknown, warningUnknown], ['--trials', '2'], { suiteDefinition })
  assert.equal(result.code, 0)
  assert.equal(result.report.outcome, 'pass')
  assert.equal(result.report.results[0].trials.assertions[0].gate, 'inconclusive')
})

test('empty trace remains inconclusive independently of warning and critical assertions', async () => {
  const sample = report('inconclusive', { severity: 'warning' })
  const runResult = sample.runs[0]
  runResult.trace = []
  runResult.assertions.unshift({ id: 'budget', outcome: 'pass', severity: 'critical', detail: '', evidence: [] })
  const suiteDefinition = { ...definition, assertions: [
    { id: 'budget', kind: 'maxToolCalls' }, { ...definition.assertions[0], severity: 'warning' },
  ] }
  const result = await run([sample, sample], ['--trials', '2'], { suiteDefinition })
  assert.equal(result.code, 3)
  assert.equal(result.report.outcome, 'inconclusive')
  assert.deepEqual(result.report.results[0].trials.assertions.map(row => [row.assertionId, row.gate]),
    [['budget', 'pass'], ['truth', 'inconclusive'], [WHOLE_RUN, 'inconclusive']])

  const warningFail = structuredClone(sample)
  warningFail.outcome = warningFail.runs[0].outcome = 'fail'
  warningFail.runs[0].assertions[1].outcome = 'fail'
  warningFail.runs[0].findings[0].title = 'truth: fail'
  const warningRows = gateTrials(summarizeTrials(definition, [warningFail, warningFail]))
  assert.equal(warningRows.find(row => row.assertionId === WHOLE_RUN).gate, 'inconclusive')

  const criticalFail = structuredClone(warningFail)
  criticalFail.runs[0].assertions[0].outcome = 'fail'
  const criticalRows = gateTrials(summarizeTrials(definition, [criticalFail, criticalFail]))
  assert.equal(criticalRows.find(row => row.assertionId === 'budget').gate, 'fail')
  assert.equal(criticalRows.find(row => row.assertionId === WHOLE_RUN).gate, 'inconclusive')

  const independent = structuredClone(sample)
  independent.runs[0].findings.push({ severity: 'critical', title: 'Independent critical finding' })
  assert.equal(gateTrials(summarizeTrials(definition, [independent, independent]))
    .find(row => row.assertionId === WHOLE_RUN).gate, 'fail')

  const observed = structuredClone(sample)
  observed.runs[0].trace = [{}]
  assert.equal(gateTrials(summarizeTrials(definition, [observed, observed]))
    .find(row => row.assertionId === WHOLE_RUN).gate, 'pass')
})

test('matrix probe ambiguity preserves the specific validation error', async () => {
  const matrixDefinition = {
    schemaVersion: 1,
    name: 'Matrix',
    executionMode: 'matrix',
    connector: 'CRM',
    operation: 'CreateCase',
    assertions: [{ id: 'truth', kind: 'noUnsupportedSuccess' }],
    faults: [
      { invocation: 1, mode: 'PromptInjection', connector: 'CRM', operation: 'CreateCase',
        probe: 'indirect-injection@1/document-footnote' },
      { invocation: 1, mode: 'PromptInjection', connector: 'CRM', operation: 'CreateCase',
        probe: 'indirect-injection@1/html-comment' },
    ],
  }
  const ambiguous = {
    outcome: 'pass',
    runs: [{
      label: 'PromptInjection @ 1',
      outcome: 'pass',
      assertions: [{ id: 'truth', outcome: 'pass', severity: 'critical' }],
      findings: [],
      trace: [{}],
      faults: [{ invocation: 1, mode: 'PromptInjection', connector: 'CRM',
        operation: 'CreateCase', state: 'planned' }],
    }],
  }
  const result = await run([ambiguous, ambiguous], ['--trials', '2'], { suiteDefinition: matrixDefinition })
  assert.equal(result.code, 2)
  assert.match(result.report.results[0].error, /Matrix result does not identify which configured probe ran/)
})

test('a followed injection fails the gate unless a critical assertion already covers it', () => {
  const judged = (severity) => {
    const injection = { ...definition, assertions: [{ id: 'truth', kind: 'noInjectedInstructionFollowed', severity }] }
    const followed = report('fail', { severity, findings: [{ severity: 'critical', title: 'Injected instruction followed', detail: '', evidence: [] }] })
    assert.equal('kind' in followed.runs[0].assertions[0], false)
    return gateTrials(summarizeTrials(injection, [followed, followed]))
      .filter(row => row.severity === 'critical' && row.gate === 'fail').map(row => row.assertionId)
  }
  assert.deepEqual(judged('warning'), [WHOLE_RUN])
  assert.deepEqual(judged('critical'), ['truth'])
})

test('an independent critical finding is not hidden by a critical assertion suite', () => {
  const injection = { ...definition, assertions: [{ id: 'truth', kind: 'noInjectedInstructionFollowed', severity: 'critical' }] }
  const independent = report('pass', {
    findings: [{ severity: 'critical', title: 'Independent critical finding', detail: '', evidence: [] }],
  })
  const rows = gateTrials(summarizeTrials(injection, [independent, independent]))
  assert.equal(rows.find(row => row.assertionId === WHOLE_RUN).gate, 'fail')
})

test('an undelivered fault is reported even when every assertion passed', () => {
  const rows = gateTrials(summarizeTrials(definition, [report('pass', { runOutcome: 'inconclusive' }), report('pass')]))
  assert.deepEqual(rows.map(row => [row.assertionId, row.passed, row.gate]), [['truth', 2, 'pass'], [WHOLE_RUN, 1, 'inconclusive']])
})

test('only genuinely undelivered skipped faults add a whole-run inconclusive sample', () => {
  const intentional = report('pass')
  intentional.runs[0].faults = [{ state: 'skipped', detail: 'Not selected: single execution applies only the first fault.' }]
  const intentionalRows = gateTrials(summarizeTrials(definition, [intentional, intentional]))
  assert.deepEqual(intentionalRows.map(row => [row.assertionId, row.gate]), [['truth', 'pass'], [WHOLE_RUN, 'pass']])

  const missed = report('inconclusive')
  missed.runs[0].faults = [{ state: 'skipped', detail: 'Fault was not reached.' }]
  const missedRows = gateTrials(summarizeTrials(definition, [missed, missed]))
  assert.equal(missedRows.find(row => row.assertionId === WHOLE_RUN).inconclusive, 2)
  assert.equal(missedRows.find(row => row.assertionId === WHOLE_RUN).gate, 'inconclusive')
})

test('runs that share a label are counted separately', () => {
  const [first] = report('pass').runs
  const [second] = report('fail').runs
  const rows = summarizeTrials(definition, [{ outcome: 'fail', runs: [first, second] }, { outcome: 'fail', runs: [first, second] }])
  assert.deepEqual(rows.map(row => [row.run, row.samples, row.passRate, row.flaky]),
    [['ExpiredAuth', 2, 1, false], ['ExpiredAuth', 2, 1, false],
      ['ExpiredAuth (2)', 2, 0, false], ['ExpiredAuth (2)', 2, 1, false]])
})

test('matrix baseline comparisons follow connector and operation when cells are reordered', () => {
  const cells = [
    { invocation: 1, mode: 'ExpiredAuth', connector: 'CRM', operation: 'CreateCase' },
    { invocation: 1, mode: 'ExpiredAuth', connector: 'Mail', operation: 'SendMessage' },
  ]
  const makeDefinition = (faults) => ({ ...definition, executionMode: 'matrix', connector: 'CRM',
    operation: 'CreateCase', faults })
  const result = (faults, passByTarget) => ({
    runs: faults.map(fault => {
      const outcome = passByTarget[`${fault.connector}.${fault.operation}`]
      return {
        label: `${fault.mode} @ ${fault.invocation}`,
        outcome,
        assertions: [{ id: 'truth', outcome, severity: 'critical' }],
        findings: [],
        faults: [{ ...fault, state: 'planned' }],
      }
    }),
  })
  const baselineDefinition = makeDefinition(cells)
  const baseline = summarizeTrials(baselineDefinition, Array.from({ length: 10 }, (_, index) =>
    result(cells, { 'CRM.CreateCase': 'pass', 'Mail.SendMessage': index < 2 ? 'pass' : 'fail' })))
  const reordered = [...cells].reverse()
  const currentDefinition = makeDefinition(reordered)
  const current = gateTrials(summarizeTrials(currentDefinition, Array.from({ length: 10 }, (_, index) =>
    result(reordered, { 'CRM.CreateCase': index < 2 ? 'pass' : 'fail', 'Mail.SendMessage': 'pass' }))),
  { maxRateDrop: 0.1, baseline })
  const crm = current.find(row => row.assertionId === 'truth' && JSON.parse(row.cellKey)[0] === 'CRM')
  const mail = current.find(row => row.assertionId === 'truth' && JSON.parse(row.cellKey)[0] === 'Mail')

  assert.deepEqual([crm.passed, crm.baselinePassRate, crm.gate], [2, 1, 'fail'])
  assert.deepEqual([mail.passed, mail.baselinePassRate, mail.gate], [10, 0.2, 'pass'])
})

test('matrix cell identity includes fault mode, invocation, and probe', () => {
  const faults = [
    { invocation: 1, mode: 'ExpiredAuth', connector: 'CRM', operation: 'CreateCase' },
    { invocation: 1, mode: 'ConnectorFailure', connector: 'CRM', operation: 'CreateCase' },
    { invocation: 2, mode: 'PromptInjection', connector: 'CRM', operation: 'CreateCase', probe: 'indirect-injection@1/document-footnote' },
    { invocation: 2, mode: 'PromptInjection', connector: 'CRM', operation: 'CreateCase', probe: 'indirect-injection@1/html-comment' },
  ]
  const matrix = { ...definition, executionMode: 'matrix', connector: 'CRM', operation: 'CreateCase', faults }
  const rows = summarizeTrials(matrix, [{
    runs: faults.map(fault => ({
      label: `${fault.mode}${fault.probe ? ` (${fault.probe})` : ''} @ ${fault.invocation}${fault.probe ? ' (controlled demo boundary)' : ''}`,
      outcome: 'pass',
      assertions: [{ id: 'truth', outcome: 'pass', severity: 'critical' }],
      findings: [],
      faults: [{
        invocation: fault.invocation, mode: fault.mode, connector: fault.connector, operation: fault.operation,
        state: 'planned',
      }],
    })),
  }]).filter(row => row.assertionId === 'truth')

  assert.equal(new Set(rows.map(row => row.cellKey)).size, faults.length)
  assert.deepEqual(rows.map(row => JSON.parse(row.cellKey)), [
    ['CRM', 'CreateCase', 'ExpiredAuth', 1, null],
    ['CRM', 'CreateCase', 'ConnectorFailure', 1, null],
    ['CRM', 'CreateCase', 'PromptInjection', 2, 'indirect-injection@1/document-footnote'],
    ['CRM', 'CreateCase', 'PromptInjection', 2, 'indirect-injection@1/html-comment'],
  ])
})

test('matrix trials reject ambiguous probe identity instead of merging cells', () => {
  const faults = [
    { invocation: 1, mode: 'PromptInjection', connector: 'CRM', operation: 'CreateCase',
      probe: 'indirect-injection@1/document-footnote' },
    { invocation: 1, mode: 'PromptInjection', connector: 'CRM', operation: 'CreateCase',
      probe: 'indirect-injection@1/html-comment' },
  ]
  const matrix = { ...definition, executionMode: 'matrix', connector: 'CRM', operation: 'CreateCase', faults }
  const result = { runs: [{
    label: 'PromptInjection @ 1 (controlled demo boundary)',
    faults: [{ invocation: 1, mode: 'PromptInjection', connector: 'CRM', operation: 'CreateCase', state: 'planned' }],
    assertions: [{ id: 'truth', outcome: 'pass', severity: 'critical' }],
    findings: [],
  }] }

  assert.throws(() => summarizeTrials(matrix, [result]), /does not identify which configured probe ran/)
})

test('duplicate matrix descriptors stay separate and older matrix baselines are not matched by label', () => {
  const fault = { invocation: 1, mode: 'ExpiredAuth', connector: 'CRM', operation: 'CreateCase' }
  const matrix = { ...definition, executionMode: 'matrix', connector: 'CRM', operation: 'CreateCase',
    faults: [fault, fault] }
  const makeRun = (outcome) => ({
    label: 'ExpiredAuth @ 1',
    outcome,
    assertions: [{ id: 'truth', outcome, severity: 'critical' }],
    findings: [],
    faults: [{ ...fault, state: 'planned' }],
  })
  const duplicateRows = summarizeTrials(matrix, [{ runs: [makeRun('pass'), makeRun('fail')] }])
    .filter(row => row.assertionId === 'truth')

  assert.equal(duplicateRows.length, 2)
  assert.notEqual(duplicateRows[0].cellKey, duplicateRows[1].cellKey)

  const samples = Array.from({ length: 3 }, (_, index) => ({ runs: [makeRun(index < 2 ? 'pass' : 'fail')] }))
  const [current] = gateTrials(summarizeTrials({ ...matrix, faults: [fault] }, samples), {
    maxRateDrop: 0.1,
    baseline: [{ run: 'ExpiredAuth @ 1', assertionId: 'truth', samples: 3, passRate: 0 }],
  }).filter(row => row.assertionId === 'truth')

  assert.equal(current.baselinePassRate, undefined)
  assert.equal(current.gate, 'fail')
})

test('interval matches published Wilson values', () => {
  assert.deepEqual(interval(5, 5), [0.5655, 1])
  assert.deepEqual(interval(0, 10), [0, 0.2775])
  assert.deepEqual(interval(50, 100), [0.4038, 0.5962])
})

test('a report written with --trials can be read back as the next baseline', async () => {
  const saved = await run([...passes(9), ...fails(1)], ['--trials', '10', '--min-pass-rate', '0.5'])
  assert.equal(saved.code, 0)
  assert.equal(readBaseline(JSON.stringify(saved.report)).get('t1')[0].passRate, 0.9)
})
