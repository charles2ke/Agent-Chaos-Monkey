import { useState } from 'react'
import { redact } from '../lab'
import type { SavedTest } from '../lab'
import { canEdit, decisions, formatTime, teamApi } from '../teamLab'
import type { Decision, TeamRecord } from '../teamLab'
import { useTeamAction } from '../useTeamHistory'
import type { TeamState } from '../useTeamHistory'

function DecisionForm({ disabled, onSave }: { disabled: boolean; onSave: (decision: Decision, note: string) => void }) {
  const [decision, setDecision] = useState<Decision | ''>('')
  const [note, setNote] = useState('')
  return (
    <form onSubmit={event => { event.preventDefault(); if (decision) onSave(decision, note.trim()) }}>
      <label>Decision<select required value={decision} onChange={event => setDecision(event.target.value as Decision | '')}><option value="">Choose a decision</option>{decisions.map(value => <option key={value}>{value}</option>)}</select></label>
      <label>Note<textarea maxLength={2000} value={note} placeholder="What in the response settles it?" onChange={event => setNote(event.target.value)} /></label>
      <button type="submit" disabled={disabled}>Save decision</button>
    </form>
  )
}

export function ReviewQueue({ team, secrets, onAddTests }: { team: TeamState; secrets: string[]; onAddTests: (tests: SavedTest[]) => string }) {
  const { heading, busy, message, error, act } = useTeamAction(team, secrets)
  if (!team.history) return null
  const { caller, records } = team.history
  // "Unclear" settles nothing, so the record stays open until someone decides pass or fail.
  const undecided = (record: TeamRecord) => (record.annotations.at(-1)?.decision ?? 'unclear') === 'unclear'
  const open = records.filter(record => record.entry.outcome === 'inconclusive' && undecided(record))
  const reviewed = records.filter(record => record.annotations.length && !open.includes(record))
  const title = (record: TeamRecord) => `${redact(record.entry.definition.name, secrets)}, ${formatTime(record.entry.startedAt)}`
  const notes = (record: TeamRecord) => record.annotations.map(note => <p key={note.id}><b>{note.decision}</b>{note.note && <> — {redact(note.note, secrets)}</>}<small>{note.author} · <time dateTime={note.createdAt}>{formatTime(note.createdAt)}</time></small></p>)

  return (
    <section className="lab-card" aria-label="Review queue">
      <h3 ref={heading} tabIndex={-1}>07 / Review queue</h3>
      <p className="lab-hint">Inconclusive team runs that nobody has settled yet. Pass: the agent did what the scenario requires. Fail: it did not. Unclear: the response does not settle it.</p>
      {error && <p role="alert" className="lab-error">{error}</p>}
      {message && <p role="status">{message}</p>}
      <div className="lab-actions">
        <button disabled={busy} onClick={() => void act(async () => onAddTests(await teamApi.labelledCases()), false)}>Add labelled cases to the local suite</button>
      </div>
      <p><strong>{open.length} waiting for review</strong> · {reviewed.length} reviewed</p>
      {!canEdit(caller.role) && open.length > 0 && <p className="lab-hint">As a viewer you can read the queue. Editors and admins record decisions.</p>}
      <div className="lab-run-grid">{open.map(record => <article className="lab-run" key={record.key} aria-label={`Review: ${title(record)}`}>
        <h4>{redact(record.entry.definition.name, secrets)}</h4>
        <small>{formatTime(record.entry.startedAt)} · {record.actor} · {record.entry.definition.agentVersion || 'unversioned'}</small>
        <h5>Scenario</h5><p>{redact(record.entry.definition.scenario, secrets)}</p>
        <h5>Redacted response</h5>
        {record.review ? <p className="lab-response">{redact(record.review.response, secrets) || 'The server kept no response text for this run.'}</p> : <p>The server has no response for this run, so there is nothing to judge it by.</p>}
        {record.review && <><h5>Undecided assertions and undelivered faults</h5>{record.review.undecided.length ? <ul>{record.review.undecided.map(item => <li key={item.id}><strong>{item.id}</strong> — {redact(item.detail, secrets)}</li>)}</ul> : <p>None recorded.</p>}</>}
        {record.annotations.length > 0 && <><h5>Earlier decisions</h5>{notes(record)}</>}
        {canEdit(caller.role) && <DecisionForm key={record.annotations.length} disabled={busy || team.loading || team.loadingMore} onSave={(decision, note) => void act(async () => {
          const safeNote = redact(note, secrets)
          if (safeNote.length > 2000) throw new Error('The redacted note exceeds 2000 characters; shorten it before saving.')
          await teamApi.annotate(record.key, decision, safeNote)
          return `Saved “${decision}” for ${title(record)}.`
        })} />}
      </article>)}</div>
      {reviewed.length > 0 && <><h4>Reviewed</h4>{reviewed.map(record => <div className="lab-saved" key={record.key}><div>
        <strong>{title(record)}</strong>
        {notes(record)}
      </div></div>)}</>}
    </section>
  )
}
