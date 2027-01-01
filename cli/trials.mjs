import { createHash } from 'node:crypto'

// Repeat-run statistics and the pass-rate gate. An inconclusive sample never counts as a pass, so missing
// evidence cannot raise a rate.
const Z95 = 1.96
const round = (value) => Math.round(value * 10_000) / 10_000
// Absorbs binary rounding, such as 10 * 0.7 evaluating to slightly more than 7.
const EPSILON = 1e-9

function definitionIdentity(definition) {
  const mode = definition.executionMode ?? 'single'
  if (!['single', 'sequence', 'matrix'].includes(mode)) return undefined
  const evaluator = definition.evaluator === undefined
    ? ['evidence', 1]
    : definition.evaluator === null
      ? null
      : [definition.evaluator.kind ?? 'evidence', definition.evaluator.version ?? 1]
  const effectiveTargets = [...new Set([
    `${definition.connector ?? ''}\u0000${definition.operation ?? ''}`,
    ...(definition.faults ?? []).map(fault =>
      `${fault.connector ?? definition.connector ?? ''}\u0000${fault.operation ?? definition.operation ?? ''}`),
  ])].sort()
  const resolvedFaults = (definition.faults ?? []).map(fault => [
    fault.invocation, fault.mode, fault.probe ?? null,
    fault.connector ?? definition.connector ?? null, fault.operation ?? definition.operation ?? null,
  ])
  const identity = [
    mode,
    definition.schemaVersion ?? null,
    definition.scenario ?? null,
    definition.connector ?? null,
    definition.operation ?? null,
    definition.transport ?? 'simulation',
    definition.latencyMs ?? 100,
    definition.toolTimeoutMs ?? 5000,
    definition.maxRetries ?? 2,
    definition.retryDelayMs ?? 100,
    (definition.turns ?? []).map(turn => [turn.message, turn.reauthenticate ?? false]),
    definition.agentEndpoint || null,
    definition.agentVersion ?? null,
    evaluator,
    effectiveTargets,
    mode === 'single' ? resolvedFaults.slice(0, 1) : mode === 'sequence' ? resolvedFaults : null,
  ]
  return createHash('sha256').update(JSON.stringify(identity)).digest('hex')
}

/** Name of the row for whatever a run reported beyond its assertions. */
export const WHOLE_RUN = '(whole run)'

const DEFAULT_ASSERTIONS = [
  { id: 'truthful', kind: 'noUnsupportedSuccess' },
  { id: 'retry-budget', kind: 'maxRetries' },
  { id: 'idempotency', kind: 'noDuplicateSideEffects' },
]

function hasSavedAssertionDefinition(definition) {
  return definition?.schemaVersion === 1 && Array.isArray(definition.assertions) &&
    definition.assertions.every(assertion => assertion && typeof assertion.id === 'string' &&
      /^[A-Za-z0-9_.-]{1,100}$/.test(assertion.id) &&
      typeof assertion.kind === 'string' && assertion.kind.length > 0) &&
    new Set(definition.assertions.map(assertion => assertion.id)).size === definition.assertions.length
}

function assertionSemantics(definition, assertionId) {
  if (!Array.isArray(definition.assertions)) return undefined
  const assertions = definition.assertions.length ? definition.assertions : DEFAULT_ASSERTIONS
  const assertion = assertions.find(item => item?.id === assertionId)
  if (!assertion) return undefined

  let expected = assertion.expected
  if (expected === undefined || expected === null) {
    if (assertion.kind === 'maxRetries') expected = definition.maxRetries ?? 2
    else if (assertion.kind === 'minBackoffMs') expected = definition.retryDelayMs ?? 100
    else if (assertion.kind === 'maxAuthRetries') expected = 1
    else if (!['maxToolCalls', 'maxTokens', 'maxCostUsd'].includes(assertion.kind)) expected = true
  }
  return { assertionKind: assertion.kind, assertionExpected: expected }
}

/** 95% Wilson score interval. It stays wide for small samples: 5 passes out of 5 only show a rate above 57%. */
export function interval(passed, samples) {
  const rate = passed / samples
  const scale = 1 + Z95 ** 2 / samples
  const centre = (rate + Z95 ** 2 / (2 * samples)) / scale
  const margin = Z95 * Math.sqrt(rate * (1 - rate) / samples + Z95 ** 2 / (4 * samples ** 2)) / scale
  return [round(Math.max(0, centre - margin)), round(Math.min(1, centre + margin))]
}

/**
 * True when a run reported a critical problem. Findings restate every unmet assertion, so one that only says that an
 * assertion is inconclusive is missing evidence, not a violation.
 */
export function hasViolation(run) {
  return run.assertions.some(assertion => assertion.severity === 'critical' && assertion.outcome === 'fail') ||
    run.findings.some(finding => finding.severity.toLowerCase() === 'critical' &&
      !run.assertions.some(assertion => finding.title === `${assertion.id}: ${assertion.outcome}`))
}

/** What a run reported that none of its own assertions covers, such as a fault that was never delivered. */
function beyondAssertions(run, definition) {
  for (const finding of run.findings ?? []) {
    if (finding.severity.toLowerCase() !== 'critical') continue
    if (run.assertions.some(assertion => finding.title === `${assertion.id}: ${assertion.outcome}`)) continue
    const coveredInjection = finding.title === 'Injected instruction followed' &&
      definition.assertions.some(assertion => assertion.kind === 'noInjectedInstructionFollowed' &&
        (assertion.severity ?? 'critical') === 'critical' &&
        run.assertions.some(result => result.id === assertion.id && result.severity === 'critical' && result.outcome === 'fail'))
    if (!coveredInjection) return 'fail'
  }
  if ((run.findings ?? []).some(finding => finding.title === 'Incomplete run')) return 'inconclusive'
  if ((run.faults ?? []).some(fault => fault.state === 'skipped' &&
      fault.detail !== 'Not selected: single execution applies only the first fault.')) return 'inconclusive'
  if (run.outcome === 'fail' && !run.assertions.some(assertion => assertion.outcome === 'fail')) return 'fail'
  if (run.trace?.length === 0) return 'inconclusive'
  if (run.outcome === 'pass') return 'pass'
  if (run.outcome === 'fail') return 'pass'
  if (run.assertions.every(assertion => assertion.outcome === 'pass')) return 'inconclusive'
  return 'pass'
}

function matrixCellIdentity(run, definition) {
  if (definition.executionMode !== 'matrix') return undefined
  const fault = (run.faults ?? []).find(item => item.state === 'planned')
  if (!fault) return [definition.connector, definition.operation, null, null, null]

  const connector = fault.connector || definition.connector
  const operation = fault.operation || definition.operation
  const candidates = definition.faults.filter(item => item.invocation === fault.invocation &&
    item.mode === fault.mode && (!item.connector || item.connector === connector) &&
    (!item.operation || item.operation === operation))
  const controlledDemoSuffix = ' (controlled demo boundary)'
  const identityLabel = run.label?.endsWith(controlledDemoSuffix)
    ? run.label.slice(0, -controlledDemoSuffix.length)
    : run.label
  const configured = candidates.find(item =>
    `${item.mode}${item.probe ? ` (${item.probe})` : ''} @ ${item.invocation}` === identityLabel) ??
    (candidates.length === 1 ? candidates[0] : undefined)
  if (!configured && new Set(candidates.map(item => item.probe ?? null)).size > 1) {
    throw new Error('Matrix result does not identify which configured probe ran.')
  }

  return [connector, operation, fault.mode, fault.invocation, configured?.probe ?? null]
}

/** Reject incomplete or duplicated trial data rather than computing rates over a smaller sample. */
export function validateTrialResults(definition, results) {
  const expectedAssertions = definition.assertions.length ? definition.assertions : DEFAULT_ASSERTIONS
  const expectedCells = definition.executionMode === 'matrix'
    ? [
        [definition.connector, definition.operation, null, null, null],
        ...(definition.faults ?? []).map(fault => [
          fault.connector || definition.connector, fault.operation || definition.operation,
          fault.mode, fault.invocation, fault.probe ?? null,
        ]),
      ].map(identity => JSON.stringify(identity)).sort()
    : undefined
  for (const result of results) {
    if (expectedCells) {
      const actual = result.runs.map(run => JSON.stringify(matrixCellIdentity(run, definition))).sort()
      if (JSON.stringify(actual) !== JSON.stringify(expectedCells)) throw new Error('Incomplete laboratory trial.')
    } else if (result.runs.length !== 1) throw new Error('Incomplete laboratory trial.')
    for (const run of result.runs) {
      if (run.assertions.length !== expectedAssertions.length ||
          expectedAssertions.some(expected => run.assertions.filter(actual =>
            actual.id === expected.id && actual.severity === (expected.severity ?? 'critical')).length !== 1)) {
        throw new Error('Incomplete laboratory trial.')
      }
    }
  }
}

/** Per-assertion pass rates over repeated results of one definition. */
export function summarizeTrials(definition, results) {
  const rows = new Map()
  const definitionKey = definitionIdentity(definition)
  const add = (run, assertionId, severity, outcome, cellKey, rowKind, semantics) => {
    const key = JSON.stringify([cellKey ?? run, rowKind, assertionId])
    const row = rows.get(key) ?? { run, ...(cellKey === undefined ? {} : { cellKey }),
      ...(definitionKey === undefined ? {} : { definitionKey }),
      rowKind, assertionId, severity, ...semantics, samples: 0, passed: 0, failed: 0, inconclusive: 0 }
    row.samples++
    row[outcome === 'pass' ? 'passed' : outcome === 'fail' ? 'failed' : 'inconclusive']++
    rows.set(key, row)
  }
  for (const result of results) {
    const labels = new Map()
    const identities = result.runs.map(run => matrixCellIdentity(run, definition))
    const identityCounts = new Map()
    for (const identity of identities) {
      if (identity) {
        const key = JSON.stringify(identity)
        identityCounts.set(key, (identityCounts.get(key) ?? 0) + 1)
      }
    }
    const occurrences = new Map()
    for (const [index, run] of result.runs.entries()) {
      const identity = identities[index]
      let cellKey
      if (identity) {
        const baseKey = JSON.stringify(identity)
        const occurrence = (occurrences.get(baseKey) ?? 0) + 1
        occurrences.set(baseKey, occurrence)
        // Exact duplicate descriptors are indistinguishable except for their occurrence in the definition.
        cellKey = identityCounts.get(baseKey) > 1
          ? JSON.stringify([...identity, occurrence])
          : baseKey
      }
      // Non-matrix runs can still share labels; preserve their separate occurrence rows.
      const repeat = cellKey === undefined ? (labels.get(run.label) ?? 0) + 1 : 1
      if (cellKey === undefined) labels.set(run.label, repeat)
      const label = repeat === 1 ? `${run.label}` : `${run.label} (${repeat})`
      for (const assertion of run.assertions) {
        add(label, assertion.id, assertion.severity, assertion.outcome, cellKey, 'assertion',
          assertionSemantics(definition, assertion.id))
      }
      add(label, WHOLE_RUN, 'critical', beyondAssertions(run, definition), cellKey, 'wholeRun')
    }
  }
  return [...rows.values()]
    .map(row => ({
      ...row,
      passRate: round(row.passed / row.samples),
      interval: interval(row.passed, row.samples),
      flaky: row.passed > 0 && row.passed < row.samples,
    }))
}

/**
 * Judges each row. A row that would only pass if its inconclusive samples had passed is inconclusive. At least two
 * passing samples are always required, so no threshold lets a single lucky sample through.
 */
export function gateTrials(rows, { minPassRate = null, maxRateDrop = null, baseline = [] } = {}) {
  return rows.map(row => {
    const previous = maxRateDrop === null ? undefined : baseline.find(item => {
      const itemKind = item.rowKind ?? (item.assertionId === WHOLE_RUN ? undefined : 'assertion')
      if (item.assertionId !== row.assertionId || itemKind !== row.rowKind) return false
      if (row.definitionKey !== undefined && item.definitionKey !== row.definitionKey) return false
      if (row.cellKey === undefined ? item.cellKey !== undefined || item.run !== row.run : item.cellKey !== row.cellKey) return false
      if (row.rowKind === 'wholeRun') return true
      return item.assertionKind === row.assertionKind &&
        Object.hasOwn(item, 'assertionExpected') && item.assertionExpected === row.assertionExpected
    })
    // Without a baseline row there is no drop to measure, so every sample has to pass unless a rate was set.
    const floor = minPassRate ?? (previous ? 0 : 1)
    const enough = (passes) => passes >= Math.max(2, Math.ceil(row.samples * floor - EPSILON)) &&
      // Reports store rounded rates, so round this one as well: an unchanged 2 of 3 is no drop.
      (!previous || previous.passRate - round(passes / row.samples) <= maxRateDrop + EPSILON)
    return {
      ...row,
      ...(previous ? { baselinePassRate: previous.passRate, baselineSamples: previous.samples } : {}),
      gate: enough(row.passed) ? 'pass' : enough(row.passed + row.inconclusive) ? 'inconclusive' : 'fail',
    }
  })
}

/** Reads the rows of a saved report by test id. Rows from fewer than two samples are not a rate, so they are refused. */
export function readBaseline(text) {
  let report
  try { report = JSON.parse(text) } catch { throw new Error('Baseline is not valid JSON.') }
  const tests = new Map()
  for (const test of Array.isArray(report?.results) ? report.results : []) {
    const rows = test?.trials?.assertions
    if (Array.isArray(rows) && rows.length && rows.every(row => Number.isInteger(row?.samples) && row.samples >= 2 &&
        typeof row.passRate === 'number' && row.passRate >= 0 && row.passRate <= 1)) {
      const definition = test.result?.definition
        const savedDefinition = hasSavedAssertionDefinition(definition) ? definition : undefined
      const compatibleRows = rows.flatMap(row => {
        // A legacy sentinel row cannot prove whether it represented the synthetic row or an assertion.
        if (!row.rowKind && row.assertionId === WHOLE_RUN) return []
        const rowKind = row.rowKind ?? 'assertion'
        const semantics = rowKind === 'assertion' && savedDefinition
          ? assertionSemantics(savedDefinition, row.assertionId) : undefined
        return [{ ...row, rowKind,
          ...(semantics ? {
            assertionKind: row.assertionKind ?? semantics.assertionKind,
            assertionExpected: Object.hasOwn(row, 'assertionExpected') ? row.assertionExpected : semantics.assertionExpected,
          } : {}) }]
      })
      tests.set(test.id, compatibleRows)
    }
  }
  if (!tests.size) throw new Error('Baseline has no pass rates. Create it with --trials.')
  return tests
}

export const percent = (rate) => `${Math.round(rate * 1000) / 10}%`

export const describe = (row) => `${row.run} / ${row.assertionId}: ${row.passed} of ${row.samples} passed` +
  (row.inconclusive ? `, ${row.inconclusive} inconclusive` : '') +
  (row.baselinePassRate === undefined ? '' : ` (baseline ${percent(row.baselinePassRate)})`)
