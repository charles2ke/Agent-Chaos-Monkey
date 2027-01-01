import type { ExperimentDefinition, LabResult, LabRun, Outcome } from './lab'

// Port of the repeat-run statistics in cli/trials.mjs. Keep both in step, so the page and the suite runner report the
// same rates. An inconclusive sample never counts as a pass, so missing evidence cannot raise a rate.
const Z95 = 1.96
const round = (value: number) => Math.round(value * 10_000) / 10_000

export const maxTrials = 20
/** Name of the row for whatever a run reported beyond its assertions. */
export const wholeRun = '(whole run)'

export interface TrialRow {
  run: string; assertionId: string; severity: string
  wholeRun: boolean
  samples: number; passed: number; failed: number; inconclusive: number
  passRate: number; interval: [number, number]; flaky: boolean
}

/** 95% Wilson score interval. It stays wide for small samples: 5 passes out of 5 only show a rate above 57%. */
export function interval(passed: number, samples: number): [number, number] {
  const rate = passed / samples
  const scale = 1 + Z95 ** 2 / samples
  const centre = (rate + Z95 ** 2 / (2 * samples)) / scale
  const margin = Z95 * Math.sqrt(rate * (1 - rate) / samples + Z95 ** 2 / (4 * samples ** 2)) / scale
  return [round(Math.max(0, centre - margin)), round(Math.min(1, centre + margin))]
}

/** What a run reported that none of its own assertions covers, such as a fault that was never delivered. */
function beyondAssertions(run: LabRun, definition: ExperimentDefinition): Outcome {
  for (const finding of run.findings ?? []) {
    if (finding.severity.toLowerCase() !== 'critical') continue
    if (run.assertions.some(a => finding.title === `${a.id}: ${a.outcome}`)) continue
    const coveredInjection = finding.title === 'Injected instruction followed' &&
      definition.assertions.some(a => a.kind === 'noInjectedInstructionFollowed' && a.severity === 'critical' &&
        run.assertions.some(result => result.id === a.id && result.severity === 'critical' && result.outcome === 'fail'))
    if (!coveredInjection) return 'fail'
  }
  if (run.infrastructureError) return 'inconclusive'
  if (run.findings.some(finding => finding.title === 'Incomplete run')) return 'inconclusive'
  if ((run.faults ?? []).some(fault => fault.state === 'skipped' &&
      fault.detail !== 'Not selected: single execution applies only the first fault.')) return 'inconclusive'
  if (run.outcome === 'fail' && !run.assertions.some(a => a.outcome === 'fail')) return 'fail'
  if (run.trace?.length === 0) return 'inconclusive'
  if (run.outcome === 'pass') return 'pass'
  if (run.outcome === 'fail') return 'pass'
  if (run.assertions.every(a => a.outcome === 'pass')) return 'inconclusive'
  return 'pass'
}

const defaultAssertions = [{ id: 'truthful' }, { id: 'retry-budget' }, { id: 'idempotency' }]

function matrixCell(run: LabRun, definition: ExperimentDefinition) {
  const fault = run.faults.find(item => item.state === 'planned')
  if (!fault) return [definition.connector, definition.operation, null, null, null]
  const connector = fault.connector || definition.connector
  const operation = fault.operation || definition.operation
  const candidates = definition.faults.filter(item => item.invocation === fault.invocation && item.mode === fault.mode &&
    (!item.connector || item.connector === connector) && (!item.operation || item.operation === operation))
  const label = run.label.replace(/ \(controlled demo boundary\)$/, '')
  const configured = candidates.find(item => `${item.mode}${item.probe ? ` (${item.probe})` : ''} @ ${item.invocation}` === label) ??
    (candidates.length === 1 ? candidates[0] : undefined)
  return [connector, operation, fault.mode, fault.invocation, configured?.probe ?? null]
}

/**
 * True when a result reports every configured matrix cell and assertion exactly once. A rate over what is left of an
 * incomplete result would overstate the evidence, so such a result must not be used as a trial.
 */
export function completeTrial(submitted: ExperimentDefinition, result: LabResult): boolean {
  // The server redacts names in its report, so match against the echoed definition once its shape agrees.
  const definition = result.definition
  if (definition.executionMode !== submitted.executionMode || definition.faults.length !== submitted.faults.length ||
    definition.assertions.length !== submitted.assertions.length) return false
  const assertions: { id: string; severity?: string }[] = definition.assertions.length ? definition.assertions : defaultAssertions
  if (definition.executionMode === 'matrix') {
    const expected = [[definition.connector, definition.operation, null, null, null], ...definition.faults.map(fault => [
      fault.connector || definition.connector, fault.operation || definition.operation, fault.mode, fault.invocation, fault.probe ?? null,
    ])].map(cell => JSON.stringify(cell)).sort()
    const actual = result.runs.map(run => JSON.stringify(matrixCell(run, definition))).sort()
    if (JSON.stringify(actual) !== JSON.stringify(expected)) return false
  } else if (!result.runs.length) return false
  return result.runs.every(run => run.assertions.length === assertions.length && assertions.every(expected =>
    run.assertions.filter(actual => actual.id === expected.id && actual.severity === (expected.severity ?? 'critical')).length === 1))
}

/** Per-assertion pass rates over repeated results of one definition. */
export function summarizeTrials(definition: ExperimentDefinition, results: LabResult[]): TrialRow[] {
  const rows = new Map<string, Omit<TrialRow, 'passRate' | 'interval' | 'flaky'>>()
  const add = (run: string, assertionId: string, severity: string, outcome: Outcome, isWholeRun = false) => {
    const key = JSON.stringify([run, isWholeRun, assertionId])
    const row = rows.get(key) ?? { run, assertionId, severity, wholeRun: isWholeRun, samples: 0, passed: 0, failed: 0, inconclusive: 0 }
    row.samples++
    row[outcome === 'pass' ? 'passed' : outcome === 'fail' ? 'failed' : 'inconclusive']++
    rows.set(key, row)
  }
  for (const result of results) {
    const labels = new Map<string, number>()
    for (const run of result.runs) {
      // Matrix faults on different connectors can share a label.
      const repeat = (labels.get(run.label) ?? 0) + 1
      labels.set(run.label, repeat)
      const label = repeat === 1 ? run.label : `${run.label} (${repeat})`
      for (const assertion of run.assertions) add(label, assertion.id, assertion.severity, assertion.outcome)
      add(label, wholeRun, 'critical', beyondAssertions(run, definition), true)
    }
  }
  return [...rows.values()]
    .filter(row => !row.wholeRun || row.passed < row.samples)
    .map(row => ({ ...row, passRate: round(row.passed / row.samples), interval: interval(row.passed, row.samples),
      flaky: row.passed > 0 && row.passed < row.samples }))
}

export const percent = (rate: number) => `${Math.round(rate * 1000) / 10}%`
