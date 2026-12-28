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
  // Only a critical assertion fails the gate, so a warning does not stand in for the finding.
  const judged = definition.assertions.some(a => a.kind === 'noInjectedInstructionFollowed' && a.severity === 'critical')
  if (!judged && run.findings.some(finding => finding.severity.toLowerCase() === 'critical' &&
      !run.assertions.some(a => finding.title === `${a.id}: ${a.outcome}`))) return 'fail'
  return run.outcome === 'pass' || run.assertions.some(a => a.outcome === run.outcome) ? 'pass' : run.outcome
}

/** Per-assertion pass rates over repeated results of one definition. */
export function summarizeTrials(definition: ExperimentDefinition, results: LabResult[]): TrialRow[] {
  const rows = new Map<string, Omit<TrialRow, 'passRate' | 'interval' | 'flaky'>>()
  const add = (run: string, assertionId: string, severity: string, outcome: Outcome) => {
    const key = JSON.stringify([run, assertionId])
    const row = rows.get(key) ?? { run, assertionId, severity, samples: 0, passed: 0, failed: 0, inconclusive: 0 }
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
      add(label, wholeRun, 'critical', beyondAssertions(run, definition))
    }
  }
  return [...rows.values()]
    .filter(row => row.assertionId !== wholeRun || row.passed < row.samples)
    .map(row => ({ ...row, passRate: round(row.passed / row.samples), interval: interval(row.passed, row.samples),
      flaky: row.passed > 0 && row.passed < row.samples }))
}

export const percent = (rate: number) => `${Math.round(rate * 1000) / 10}%`
