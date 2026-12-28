import { useState } from 'react'
import type { ChangeEvent } from 'react'
import { parseImport, redact, safeDefinition, safeIdentifier, validateHistory } from '../lab'
import type { ExperimentDefinition, HistoryEntry } from '../lab'
import { canEdit, formatTime, meanScore, scoreChange, teamApi } from '../teamLab'
import type { TeamRecord } from '../teamLab'
import { useTeamAction } from '../useTeamHistory'
import type { TeamState } from '../useTeamHistory'

const trendLength = 20
const recentRuns = 5
const sourceText = { run: 'run by', import: 'imported by', shadow: 'judged without faults by' }

function Trend({ records }: { records: TeamRecord[] }) {
  const runs = records.map(r => ({ key: r.key, time: Date.parse(r.entry.startedAt), score: meanScore(r.entry.scores) })).sort((a, b) => a.time - b.time).slice(-trendLength)
  const baseline = records.find(r => r.baseline)
  const baselineScore = baseline ? meanScore(baseline.entry.scores) : null
  if (runs.filter(run => run.score !== null).length < 2) return <p className="lab-hint">A trend needs at least two scored runs.</p>
  const x = (index: number) => 8 + index * 244 / (runs.length - 1)
  const y = (score: number) => 8 + (100 - score) * .48
  // A run without a score leaves a gap instead of a line through a value nobody measured.
  const path = runs.map((run, i) => run.score === null ? '' : `${i > 0 && runs[i - 1].score !== null ? 'L' : 'M'}${x(i)} ${y(run.score)}`).join('')
  return (
    <figure className="lab-trend">
      <svg viewBox="0 0 260 64" aria-hidden="true">
        <path className="lab-trend__frame" d="M8 8H252M8 56H252" />
        {baselineScore !== null && <path className="lab-trend__baseline" d={`M8 ${y(baselineScore)}H252`} />}
        <path className="lab-trend__line" d={path} />
        {runs.map((run, i) => run.score !== null && <circle key={run.key} cx={x(i)} cy={y(run.score)} r="3" />)}
      </svg>
      <figcaption>Scores (0 to 100) of the last {runs.length} runs, oldest first: {runs.map(run => run.score ?? 'not scored').join(', ')}.{baselineScore !== null && ` Dashed line: baseline ${baselineScore}.`}</figcaption>
    </figure>
  )
}

function Change({ record, baseline, complete }: { record: TeamRecord; baseline: TeamRecord | undefined; complete: boolean }) {
  if (record.baseline) return <>this is the baseline</>
  if (!baseline) return <>{complete ? 'no baseline set' : 'no baseline among the records shown'}</>
  const result = scoreChange(record.entry.scores, baseline.entry.scores)
  if (!result) return <>no run was scored both here and in the baseline</>
  const total = Math.max(record.entry.scores.length, baseline.entry.scores.length)
  const { change, compared } = result
  return <><b className={change > 0 ? 'lab-outcome--pass' : change < 0 ? 'lab-outcome--fail' : undefined}>{change > 0 ? '+' : change < 0 ? '−' : '±'}{Math.abs(change)}</b> against the baseline{compared < total && ` (${compared} of ${total} runs scored in both)`}</>
}

export function TeamHistory({ team, keyMissing, secrets, disabled, onLoad, onExport }: {
  team: TeamState; keyMissing: boolean; secrets: string[]; disabled: boolean
  onLoad: (definition: ExperimentDefinition) => void; onExport: (entries: HistoryEntry[]) => void
}) {
  const { heading, busy, message, error, act } = useTeamAction(team, secrets)
  const [deleting, setDeleting] = useState('')
  const { history } = team
  const role = history?.caller.role ?? 'viewer'
  const records = history?.records ?? []
  const complete = history !== null && history.rejected === 0 && history.total <= records.length
  const experiments = [...new Set(records.map(record => record.experiment))].map(id => [id, records.filter(record => record.experiment === id)] as const)

  function importFile(event: ChangeEvent<HTMLInputElement>) {
    const file = event.target.files?.[0]
    event.target.value = ''
    if (!file) return
    void act(async () => {
      if (file.size > 1_000_000) throw new Error('Import exceeds 1 MB')
      const entries = validateHistory(parseImport(await file.text())).map(h => ({ ...h, id: safeIdentifier(h.id, secrets), definition: safeDefinition(h.definition, secrets) }))
      const { imported, skipped } = await teamApi.importHistory(entries)
      return `Imported ${imported} records into the team history, skipped ${skipped}.`
    })
  }

  function row(record: TeamRecord) {
    const { entry } = record
    const name = redact(entry.definition.name, secrets)
    const time = formatTime(entry.startedAt)
    const score = meanScore(entry.scores)
    const baseline = records.find(r => r.experiment === record.experiment && r.baseline)
    return (
      <div className="lab-saved" key={record.key}>
        <div>
          <strong>{name} · {entry.outcome}</strong>{record.baseline && <span className="lab-outcome">Baseline</span>}
          <small><time dateTime={entry.startedAt}>{time}</time> · {sourceText[record.source]} {record.actor} · {entry.definition.agentVersion || 'unversioned'} · {entry.simulated ? 'simulated' : 'live'}</small>
          <small>Score {score ?? '—'}{entry.scores.length > 1 && ` (${entry.scores.map(s => s ?? '—').join(' / ')})`} · <Change record={record} baseline={baseline} complete={complete} /></small>
        </div>
        <button disabled={disabled} aria-label={`Load into editor: ${name}, ${time}`} onClick={() => onLoad(entry.definition)}>Load into editor</button>
        {canEdit(role) && !record.baseline && <button disabled={busy} aria-label={`Set as baseline: ${name}, ${time}`} onClick={() => void act(async () => { await teamApi.setBaseline(record.key); return `The run of ${time} is now the baseline of ${name}.` })}>Set as baseline</button>}
        {role === 'admin' && (deleting === record.key
          ? <>
            <button disabled={busy} aria-label={`Delete for the whole team: ${name}, ${time}`} onClick={() => void act(async () => { await teamApi.remove(record.key); setDeleting(''); return `Deleted the run of ${time} from the team history.` })}>Delete for the whole team</button>
            <button disabled={busy} onClick={() => setDeleting('')}>Keep record</button>
          </>
          : <button disabled={busy} aria-label={`Delete record: ${name}, ${time}`} onClick={() => setDeleting(record.key)}>Delete record</button>)}
      </div>
    )
  }

  return (
    <section className="lab-card" aria-label="Team history">
      <h3 ref={heading} tabIndex={-1}>06 / Team history</h3>
      <p className="lab-hint">Shared by everyone with access to this server, which records every live run by itself. The local history above stays in this browser.</p>
      {keyMissing ? <p>Enter the team access key at the top of this page to load the team history.</p> : <>
        <p role="status">{team.loading ? 'Loading team history…' : history ? `Signed in as ${history.caller.name} (${role}). Showing ${records.length} of ${history.total} records, newest first.` : ''}</p>
        {history !== null && history.rejected > 0 && <p className="lab-warning" role="status">{history.rejected} {history.rejected === 1 ? 'record' : 'records'} cannot be shown because {history.rejected === 1 ? 'its' : 'their'} format is not valid for this page.</p>}
        {team.error && <p role="alert" className="lab-error">Team history not loaded: {redact(team.error, secrets)}</p>}
        {error && <p role="alert" className="lab-error">{error}</p>}
        {message && <p role="status">{message}</p>}
        <div className="lab-actions">
          <button disabled={team.loading} onClick={() => void team.reload()}>Refresh</button>
          <button disabled={!records.length} onClick={() => onExport(records.map(record => record.entry))}>Export team history</button>
          {history !== null && canEdit(role) && <label className="lab-upload">Import into team history<input aria-label="Import into team history" type="file" accept=".json,application/json" disabled={busy} onChange={importFile} /></label>}
        </div>
        {history !== null && !canEdit(role) && <p className="lab-hint">As a viewer you can read, load, and export records. Editors set baselines and import; admins also delete.</p>}
        {history !== null && !records.length && !history.rejected && <p>No team records yet. Run a live experiment, or import a local export.</p>}
        {experiments.map(([experiment, runs]) => <article className="lab-experiment" key={experiment}>
          <h4>{redact(runs[0].entry.definition.name, secrets)} <small>{runs.length} {runs.length === 1 ? 'run' : 'runs'} of this definition</small></h4>
          <Trend records={runs} />
          {runs.slice(0, recentRuns).map(row)}
          {runs.length > recentRuns && <details><summary>{runs.length - recentRuns} older runs</summary>{runs.slice(recentRuns).map(row)}</details>}
        </article>)}
      </>}
    </section>
  )
}
