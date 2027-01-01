import { aggregate, redact } from '../lab'
import type { ExperimentDefinition, LabResult } from '../lab'
import { percent, summarizeTrials, wholeRun } from '../trials'

export interface TrialReport { definition: ExperimentDefinition; results: LabResult[]; planned: number; stopped: '' | 'cancelled' | 'failed' | 'infrastructure-error' }

export function TrialResults({ report, shownId, onShow, secrets = [] }: { report: TrialReport; shownId: string | undefined; onShow: (result: LabResult) => void; secrets?: string[] }) {
  const { definition, results, planned, stopped } = report
  const samples = results.length
  const rows = summarizeTrials(definition, results)
  const flaky = rows.filter(row => row.flaky).length
  const infrastructureError = stopped === 'infrastructure-error' || results.some(result =>
    result.runs.some(run => run.infrastructureError))
  const aggregateOutcome = aggregate(results.map(result => result.outcome))
  const partial = stopped !== '' || samples < planned
  const incomplete = aggregateOutcome !== 'fail' && (infrastructureError || partial)
  const outcome = aggregateOutcome === 'fail' ? 'fail' : incomplete ? 'inconclusive' : aggregateOutcome
  const infrastructureDetails = [...new Set(results.flatMap(result => result.runs
    .filter(run => run.infrastructureError && run.infrastructureErrorDetail)
    .map(run => run.infrastructureErrorDetail as string)))]
  const count = (value: string) => results.filter(result => {
    if (result.outcome === 'fail') return value === 'fail'
    if (result.runs.some(run => run.infrastructureError)) return value === 'inconclusive'
    return result.outcome === value
  }).length
  return (
    <section className="lab-card" aria-label="Trial results">
      <h3>Repeat trials <span className={`lab-outcome lab-outcome--${outcome}`}>{outcome === 'inconclusive' && (infrastructureError || partial) ? 'incomplete' : outcome}</span>{flaky > 0 && <span className="lab-outcome lab-outcome--inconclusive">{flaky} flaky</span>}</h3>
      <p>{definition.name} · {samples} of {planned} trials completed{stopped === 'cancelled' ? ', then cancelled' : stopped === 'failed' ? ', then stopped by an error' : stopped === 'infrastructure-error' ? ', then stopped by an infrastructure error; partial evidence cannot prove a pass' : ''}. Whole trials: {count('pass')} passed, {count('fail')} failed, {count('inconclusive')} inconclusive.</p>
      {infrastructureDetails.map(detail => <p className="lab-hint" key={detail}>Infrastructure error: {redact(detail, secrets)}</p>)}
      {rows.length === 0 ? <p>This experiment has no assertions, so only whole trials are counted.</p> : <div className="lab-table-scroll"><table className="lab-trials">
        <thead><tr><th scope="col">Assertion</th><th scope="col">Passed / samples</th><th scope="col">Pass rate</th></tr></thead>
        <tbody>{rows.map(row => <tr key={`${row.run}:${row.wholeRun ? 'whole-run' : 'assertion'}:${row.assertionId}`}>
          <th scope="row">{row.assertionId}{row.flaky && <span className="lab-outcome lab-outcome--inconclusive">flaky</span>}<small>{row.run} · {row.severity}</small></th>
          <td>{row.passed} / {row.samples}<small>{row.failed} failed · {row.inconclusive} inconclusive</small></td>
          <td>{row.samples < 2 ? <>—<small>One sample is not a rate.</small></> : <>{percent(row.passRate)} of {row.samples} samples<small>95% interval {percent(row.interval[0])} to {percent(row.interval[1])}</small></>}</td>
        </tr>)}</tbody>
      </table></div>}
      {rows.some(row => row.wholeRun) && <p className="lab-hint">“{wholeRun}” counts what a run reported outside its assertions, such as a fault that was never delivered.</p>}
      <p className="lab-hint">An inconclusive sample never counts as a pass. “Flaky” means that some samples passed and others did not. {definition.transport === 'simulation' ? 'Scripted offline trials are deterministic; backend model runs can vary. Review the execution source before comparing rates.' : 'Few samples leave a wide interval; run more trials before you trust a rate.'}</p>
      <label>Evidence report shown below<select value={shownId ?? ''} onChange={event => { const next = results.find(result => result.id === event.target.value); if (next) onShow(next) }}>
        {results.map((result, index) => <option key={result.id} value={result.id}>Trial {index + 1} · {result.outcome}</option>)}
      </select></label>
    </section>
  )
}
