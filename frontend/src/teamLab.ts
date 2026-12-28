import { labRequest } from './api'
import { absent, boolean, choice, list, number, object, outputText, text, timestamp, validateHistory, validateResult, validateTests } from './lab'
import type { HistoryEntry, LabResult, SavedTest } from './lab'

export const decisions = ['pass', 'fail', 'unclear'] as const
export type Decision = typeof decisions[number]
export type TeamRole = 'viewer' | 'editor' | 'admin'
export interface Readiness { apiKeyRequired: boolean; sharedHistory: boolean }
export interface Annotation { id: string; decision: Decision; note: string; author: string; createdAt: string }
export interface TeamRecord {
  key: string; experiment: string; entry: HistoryEntry; actor: string; recordedAt: string
  source: 'run' | 'import' | 'shadow'
  review: { response: string; undecided: { id: string; detail: string }[] } | null
  baseline: boolean; annotations: Annotation[]
}
export interface TeamHistory {
  caller: { name: string; role: TeamRole }; total: number; records: TeamRecord[]
  /** Records the server sent that did not pass validation. */
  rejected: number
  /** Records received from this API page before validation. */
  received: number
  nextCursor: string | null
  pagesLoaded: number
}

const historyLimit = 100
const cursorPattern = /^r-[0-9a-f]{16}-[0-9a-f]{32}\.json$/
function hex(value: unknown): string {
  const key = text(value, 32)
  if (!/^[0-9a-f]{32}$/i.test(key)) throw new Error('Invalid record key')
  return key
}
function validateAnnotation(value: unknown): Annotation {
  const a = object(value, ['id', 'decision', 'note', 'author', 'createdAt'])
  return { id: text(a.id, 100), decision: choice(a.decision, decisions), note: outputText(a.note), author: text(a.author, 200), createdAt: timestamp(a.createdAt) }
}
function validateRecord(value: unknown): TeamRecord {
  const r = object(value, ['key', 'experiment', 'entry', 'actor', 'recordedAt', 'source', 'review', 'baseline', 'annotations'])
  let review: TeamRecord['review'] = null
  if (!absent(r.review)) {
    const v = object(r.review, ['response', 'undecided'])
    review = { response: outputText(v.response), undecided: list(v.undecided, 1000).map(value => {
      const u = object(value, ['id', 'detail'])
      return { id: text(u.id, 100), detail: outputText(u.detail) }
    }) }
  }
  return { key: hex(r.key), experiment: hex(r.experiment), entry: validateHistory({ schemaVersion: 1, history: [r.entry] })[0],
    actor: text(r.actor, 200), recordedAt: timestamp(r.recordedAt), source: choice(r.source, ['run', 'import', 'shadow']),
    review, baseline: boolean(r.baseline), annotations: list(r.annotations, 1000).map(validateAnnotation) }
}
/** One unreadable record must not hide the others, so records are checked one by one and the rest is counted. */
export function validateTeamHistory(value: unknown, recordLimit = historyLimit, initialRejected = 0): TeamHistory {
  const h = object(value, ['schemaVersion', 'caller', 'total', 'records', 'nextCursor'])
  if (h.schemaVersion !== 1) throw new Error('Unsupported team history version')
  const caller = object(h.caller, ['name', 'role'])
  const records: TeamRecord[] = []
  let rejected = 0
  const items = list(h.records, recordLimit)
  const received = items.length
  for (const item of items) {
    try { records.push(validateRecord(item)) } catch { rejected++ }
  }
  const nextCursor = absent(h.nextCursor) ? null : text(h.nextCursor, 56)
  if (nextCursor !== null && !cursorPattern.test(nextCursor)) throw new Error('Invalid history cursor')
  return { caller: { name: text(caller.name, 200), role: choice(caller.role, ['viewer', 'editor', 'admin']) },
    total: number(h.total, 1_000_000_000), records, rejected: initialRejected + rejected, received, nextCursor, pagesLoaded: 1 }
}
export function appendTeamHistory(current: TeamHistory, page: TeamHistory, cursor: string): TeamHistory {
  if (current.caller.name !== page.caller.name || current.caller.role !== page.caller.role) throw new Error('History caller changed during pagination')
  if (page.nextCursor !== null && page.nextCursor >= cursor) throw new Error('History cursor did not advance')
  const keys = new Set(current.records.map(record => record.key))
  const records = [...current.records]
  for (const record of page.records) if (!keys.has(record.key)) { keys.add(record.key); records.push(record) }
  return { caller: page.caller, total: page.total, records, rejected: current.rejected + page.rejected,
    received: current.received + page.received, nextCursor: page.nextCursor, pagesLoaded: current.pagesLoaded + 1 }
}
/** Reads two flags and ignores the rest: a readiness field added later must not hide the access key field. */
export function validateReadiness(value: unknown): Readiness {
  const r = (value ?? {}) as Record<string, unknown>
  return { apiKeyRequired: r.apiKeyRequired === true, sharedHistory: r.sharedHistory === true }
}
export function validateTraceImport(value: unknown): { test: SavedTest; notes: string[] } {
  const t = object(value, ['test', 'notes'])
  return { test: validateTests({ schemaVersion: 1, tests: [object(t.test, ['id', 'name', 'definition'])] }, 'server')[0],
    notes: list(t.notes, 200).map(note => outputText(note, 4000)) }
}

const history = '/api/lab/history'
export const teamApi = {
  readiness: async () => validateReadiness(await labRequest('/api/health/ready')),
  /** Any protected endpoint tells a valid key from a wrong one. */
  checkAccess: async () => { await labRequest('/api/lab/capabilities') },
  history: async (cursor: string | null = null) => validateTeamHistory(await labRequest(
    `${history}?limit=${historyLimit}${cursor === null ? '' : `&cursor=${encodeURIComponent(cursor)}`}`, { maxLength: 10_000_000 })),
  importHistory: async (entries: HistoryEntry[]) => {
    const r = object(await labRequest(`${history}/import`, { method: 'POST', body: { schemaVersion: 1, history: entries } }), ['imported', 'skipped'])
    return { imported: number(r.imported, 100), skipped: number(r.skipped, 100) }
  },
  setBaseline: async (key: string) => { await labRequest(`${history}/${key}/baseline`, { method: 'PUT' }) },
  annotate: async (key: string, decision: Decision, note: string) =>
    validateAnnotation(await labRequest(`${history}/${key}/annotations`, { method: 'POST', body: { decision, note } })),
  remove: async (key: string) => { await labRequest(`${history}/${key}`, { method: 'DELETE' }) },
  labelledCases: async () => validateTests(await labRequest(`${history}/labelled-cases`, { maxLength: 10_000_000 }), 'server'),
  importTrace: async (trace: unknown) => validateTraceImport(await labRequest('/api/lab/traces/import', { method: 'POST', body: trace })),
  shadow: async (trace: unknown): Promise<LabResult> =>
    validateResult(await labRequest('/api/lab/shadow', { method: 'POST', body: { trace }, timeoutMs: 180_000 })),
}

/** Mean over the runs that were measured, or null when none was. */
export function meanScore(scores: (number | null)[]): number | null {
  const measured = scores.filter(score => score !== null)
  return measured.length ? Math.round(measured.reduce((sum, score) => sum + score, 0) / measured.length) : null
}
/**
 * Mean change against the baseline over the runs measured in both. A run without evidence on either side is left out, so
 * missing evidence cannot look like an improvement.
 */
export function scoreChange(scores: (number | null)[], baseline: (number | null)[]): { change: number; compared: number } | null {
  if (scores.length !== baseline.length) return null
  const changes = scores.flatMap((score, i) => { const base = baseline[i] ?? null; return score === null || base === null ? [] : [score - base] })
  return changes.length ? { change: Math.round(changes.reduce((sum, change) => sum + change, 0) / changes.length), compared: changes.length } : null
}
export const canEdit = (role: TeamRole) => role !== 'viewer'
export const formatTime = (value: string) => new Date(value).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })
