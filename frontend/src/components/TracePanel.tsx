import { useRef, useState } from 'react'
import type { ChangeEvent } from 'react'
import { parseImport, redact } from '../lab'
import type { SavedTest } from '../lab'
import { teamApi } from '../teamLab'

export function TracePanel({ live, staticDemo, running, secrets, onAddTest, onJudge }: {
  live: boolean; staticDemo: boolean; running: boolean; secrets: string[]
  onAddTest: (test: SavedTest) => string; onJudge: (trace: unknown) => Promise<void>
}) {
  const [file, setFile] = useState<{ name: string; trace: unknown } | null>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const [notes, setNotes] = useState<string[]>([])
  const latestSelection = useRef(0)
  const reset = () => { setMessage(''); setError(''); setNotes([]) }

  async function choose(event: ChangeEvent<HTMLInputElement>) {
    const selection = ++latestSelection.current
    const input = event.currentTarget
    const chosen = input.files?.[0]
    reset(); setFile(null)
    if (!chosen) return
    try {
      if (chosen.size > 1_000_000) throw new Error('Import exceeds 1 MB')
      const trace = parseImport(await chosen.text())
      if (!trace || typeof trace !== 'object' || Array.isArray(trace)) throw new Error('Expected a JSON object')
      const requestBytes = (value: unknown) => new TextEncoder().encode(JSON.stringify(value)).byteLength
      if (requestBytes(trace) > 262_144 || requestBytes({ trace }) > 262_144) throw new Error('Trace request exceeds 256 KB')
      if (selection !== latestSelection.current) return
      setFile({ name: chosen.name, trace })
    } catch (caught) {
      if (selection !== latestSelection.current) return
      input.value = ''
      setError(redact(`Trace rejected: ${caught instanceof Error ? caught.message : 'invalid file'}`, secrets))
    }
  }
  async function createCase() {
    if (!file) return
    reset(); setBusy(true)
    try {
      const imported = await teamApi.importTrace(file.trace)
      setMessage(onAddTest(imported.test)); setNotes(imported.notes)
    } catch (caught) { setError(redact(`Trace not imported: ${caught instanceof Error ? caught.message : 'request failed'}`, secrets)) }
    finally { setBusy(false) }
  }

  const blocked = !live || !file || busy || running
  return (
    <section className="lab-card" aria-label="Captured trace">
      <h3>Captured trace</h3>
      <p className="lab-hint">Start from a run your agent already had. Turn it into a regression case, or judge it as it happened, without injected faults. The file goes to your backend and is not stored in this browser.</p>
      {!live && <p>{staticDemo ? 'Not available on GitHub Pages: reading a trace needs the backend. Run it locally to use this.' : 'Live mode only. Opt in to the live tool gateway under “Agent connection & live boundary” to use a trace.'}</p>}
      <label className="lab-upload">Trace file (JSON)<input aria-label="Trace file (JSON)" type="file" accept=".json,application/json" disabled={!live || busy} onChange={event => void choose(event)} /></label>
      <div className="lab-actions">
        <button disabled={blocked} onClick={() => void createCase()}>Create a regression case</button>
        <button disabled={blocked} onClick={() => { reset(); if (file) void onJudge(file.trace) }}>Judge without injecting faults</button>
      </div>
      {error && <p role="alert" className="lab-error">{error}</p>}
      {message && <div role="status"><p>{message}</p>{notes.length > 0 && <><strong>Notes on the import</strong><ul>{notes.map((note, i) => <li key={i}>{redact(note, secrets)}</li>)}</ul></>}</div>}
    </section>
  )
}
