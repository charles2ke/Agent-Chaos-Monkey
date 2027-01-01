import { useEffect, useRef, useState } from 'react'
import type { ChangeEvent } from 'react'
import { findAgentProfile, labRequest, setAccessKey } from '../api'
import type { AgentProfileInfo } from '../api'
import { aggregate, assertionKinds, defaultDefinition, faultModes, numericLimits, parseImport, probes, readStorage, redact, safeDefinition, safeIdentifier, safeTests, storageKey, summarize, validateDefinition, validateHistory, validateResult, validateTests } from '../lab'
import type { Assertion, ExecutionSource, ExperimentDefinition, LabResult, SavedTest, TestStatus } from '../lab'
import { simulateLab } from '../labSimulation'
import { teamApi } from '../teamLab'
import type { Readiness } from '../teamLab'
import { completeTrial, maxTrials } from '../trials'
import { useTeamHistory } from '../useTeamHistory'
import { AgentProfileHint, AgentProfileOptions } from './AgentProfiles'
import { ReviewQueue } from './ReviewQueue'
import { TeamAccess } from './TeamAccess'
import type { AccessState } from './TeamAccess'
import { TeamHistory } from './TeamHistory'
import { TracePanel } from './TracePanel'
import { TrialResults } from './TrialResults'
import type { TrialReport } from './TrialResults'
import './laboratory.css'

const staticDemo = import.meta.env.VITE_STATIC_DEMO === 'true'
function executionSource(definition: ExperimentDefinition, backendSimulation: boolean): ExecutionSource {
  if (definition.transport === 'simulation') return backendSimulation ? 'backend-simulation' : 'offline-simulation'
  return definition.transport
}

function download(name: string, data: unknown) {
  const url = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' }))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = name
  anchor.click()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}

export function LaboratoryPage({ agentProfiles = [], onAccessGranted }: { agentProfiles?: AgentProfileInfo[]; onAccessGranted?: () => void }) {
  const [initial] = useState(readStorage)
  const [definition, setDefinition] = useState<ExperimentDefinition>({ ...initial.definition, transport: 'simulation' })
  const [tests, setTests] = useState(initial.tests)
  const [history, setHistory] = useState(initial.history)
  const [warning, setWarning] = useState(initial.warning)
  const [error, setError] = useState('')
  const [apiKey, setApiKey] = useState('')
  const [usedAgentKeys, setUsedAgentKeys] = useState<string[]>([])
  const [backendSimulation, setBackendSimulation] = useState(false)
  const [result, setResult] = useState<LabResult | null>(null)
  const [resultExecutionSource, setResultExecutionSource] = useState<ExecutionSource | null>(null)
  const [running, setRunning] = useState(false)
  const [search, setSearch] = useState('')
  const [selectedTest, setSelectedTest] = useState<string | null>(null)
  const [testStatuses, setTestStatuses] = useState<Record<string, TestStatus>>(initial.statuses)
  const [compareId, setCompareId] = useState('')
  const [compareOtherId, setCompareOtherId] = useState('')
  const [notice, setNotice] = useState('')
  const [storageEnabled, setStorageEnabled] = useState(!initial.warning)
  const [teamKey, setTeamKey] = useState('')
  const [usedTeamKeys, setUsedTeamKeys] = useState<string[]>([])
  const [access, setAccess] = useState<AccessState>('unset')
  const [accessError, setAccessError] = useState('')
  const [readiness, setReadiness] = useState<Readiness | null>(null)
  const [trials, setTrials] = useState(1)
  const [trialReport, setTrialReport] = useState<TrialReport | null>(null)
  const [progress, setProgress] = useState<{ done: number; planned: number } | null>(null)
  const cancellation = useRef<AbortController | null>(null)
  const latestTeamKey = useRef('')
  const deletingTeamKey = useRef(false)
  const latestAgentKey = useRef('')
  const committedAgentKey = useRef('')
  const deletingAgentKey = useRef(false)
  const teamKeyRevision = useRef(0)
  const runButton = useRef<HTMLButtonElement>(null)
  const nameInput = useRef<HTMLInputElement>(null)
  const secrets = [apiKey, ...usedAgentKeys, teamKey, ...usedTeamKeys]
  const live = !staticDemo && definition.transport === 'gateway'
  const teamKeyMissing = readiness?.apiKeyRequired === true && access !== 'accepted'
  const showTeam = live && readiness?.sharedHistory === true
  const team = useTeamHistory(showTeam && !teamKeyMissing)

  useEffect(() => {
    if (staticDemo) return
    let current = true
    // Without a reachable backend the page keeps working with simulations only.
    teamApi.readiness().then(value => { if (current) setReadiness(value) }, () => {})
    return () => { current = false }
  }, [live])

  useEffect(() => {
    if (!showTeam || readiness?.apiKeyRequired !== true || teamKey || access !== 'unset') return
    let current = true
    const revision = teamKeyRevision.current
    const checkedKey = latestTeamKey.current
    void teamApi.checkAccess().then(() => {
      if (!current || revision !== teamKeyRevision.current || checkedKey !== latestTeamKey.current) return
      setAccess('accepted')
      setAccessError('')
      onAccessGranted?.()
    }, () => {
      // Ambient server credentials are optional; leave manual key entry available when the probe fails.
    })
    return () => { current = false }
  }, [showTeam, readiness?.apiKeyRequired, teamKey, access, onAccessGranted])

  useEffect(() => {
    if (running || !cancellation.current?.signal.aborted) return
    // The used cancel button is gone, so the focus goes back to where the trials were started.
    cancellation.current = null
    runButton.current?.focus()
  }, [running])

  useEffect(() => {
    if (!storageEnabled) return
    try {
      const secrets = [apiKey, ...usedAgentKeys, teamKey, ...usedTeamKeys]
      const safe = safeDefinition(validateDefinition(definition, 'server'), secrets)
      localStorage.setItem(storageKey, JSON.stringify({
        schemaVersion: 1,
        definition: safe,
        tests: safeTests(tests, secrets),
        history: history.map(h => ({ ...h, id: safeIdentifier(h.id, secrets), definition: safeDefinition(h.definition, secrets) })),
        statuses: Object.fromEntries(tests.filter(t => testStatuses[t.id]).map(t => [safeIdentifier(t.id, secrets), testStatuses[t.id]])),
      }))
    } catch (caught) {
      if (caught instanceof DOMException) queueMicrotask(() => setWarning('Browser storage unavailable or quota exceeded. Your work remains in memory; export it now.'))
      // Incomplete edits are kept in memory until the definition is valid.
    }
  }, [definition, tests, history, apiKey, usedAgentKeys, teamKey, usedTeamKeys, storageEnabled, testStatuses])

  function change<K extends keyof ExperimentDefinition>(key: K, value: ExperimentDefinition[K]) {
    setDefinition(current => ({ ...current, [key]: value }))
  }
  function rememberAgentKey(key: string) {
    if (key) setUsedAgentKeys(current => current.includes(key) ? current : [...current, key])
  }
  function changeAgentKey(value: string) {
    const previous = latestAgentKey.current
    let prefix = 0
    while (prefix < previous.length && prefix < value.length && previous[prefix] === value[prefix]) prefix++
    let suffix = 0
    while (suffix < previous.length - prefix && suffix < value.length - prefix &&
      previous[previous.length - 1 - suffix] === value[value.length - 1 - suffix]) suffix++
    const removed = previous.length - prefix - suffix
    const inserted = value.length - prefix - suffix
    if (removed > 0 && !deletingAgentKey.current) rememberAgentKey(previous)
    if (removed === 0 && inserted > 0 && previous !== '' && previous === committedAgentKey.current)
      rememberAgentKey(previous)
    deletingAgentKey.current = removed > 0 && inserted === 0
    latestAgentKey.current = value
    setApiKey(value)
  }
  function commitAgentKey() {
    committedAgentKey.current = latestAgentKey.current
    deletingAgentKey.current = false
    rememberAgentKey(committedAgentKey.current)
  }
  function changeTeamKey(value: string) {
    const normalized = value.trim()
    const previous = latestTeamKey.current
    let prefix = 0
    while (prefix < previous.length && prefix < normalized.length && previous[prefix] === normalized[prefix]) prefix++
    let suffix = 0
    while (suffix < previous.length - prefix && suffix < normalized.length - prefix &&
      previous[previous.length - 1 - suffix] === normalized[normalized.length - 1 - suffix]) suffix++
    const removed = previous.length - prefix - suffix
    const inserted = normalized.length - prefix - suffix
    if (removed > 0 && !deletingTeamKey.current) rememberTeamKey(previous)
    deletingTeamKey.current = removed > 0 && inserted === 0
    latestTeamKey.current = normalized
    setAccessKey(normalized); setTeamKey(normalized); setAccess('unset'); setAccessError('')
  }
  function rememberTeamKey(key: string) {
    if (key) setUsedTeamKeys(current => current.includes(key) ? current : [...current, key])
  }
  async function applyTeamKey() {
    const checked = teamKey
    rememberTeamKey(checked)
    setAccess('checking'); setAccessError('')
    let failure = ''
    try { await teamApi.checkAccess() }
    catch (caught) { failure = redact(caught instanceof Error ? caught.message : 'The key could not be checked', [checked]) }
    if (latestTeamKey.current !== checked) return
    setAccess(failure ? 'rejected' : 'accepted'); setAccessError(failure)
    if (!failure) onAccessGranted?.()
  }
  function remember(result: LabResult) {
    setHistory(current => [summarize(result, secrets), ...current].slice(0, 100))
  }
  async function runOnce(validated: ExperimentDefinition, signal: AbortSignal): Promise<LabResult> {
    if (validated.transport === 'simulation' && !backendSimulation) return simulateLab(validated)
    if (staticDemo) throw new Error('Backend execution is unsupported on GitHub Pages. Run the backend locally.')
    if (validated.transport !== 'simulation' && !validated.agentEndpoint) throw new Error('Live gateway requires an agent endpoint.')
    return validateResult(await labRequest('/api/lab/run', { method: 'POST', signal, timeoutMs: 180_000,
      body: { definition: validated, ...(apiKey ? { agentApiKey: apiKey } : {}) } }))
  }
  async function run(candidate = definition, testId = selectedTest, planned = trials) {
    if (running) return
    setError(''); setNotice(''); setRunning(true); setResult(null); setTrialReport(null)
    setResultExecutionSource(null)
    const runSource = executionSource(candidate, backendSimulation)
    const controller = cancellation.current = new AbortController()
    const results: LabResult[] = []
    let stopped: TrialReport['stopped'] = ''
    try {
      const validated = validateDefinition(candidate)
      if (validated.executionMode === 'single' && validated.faults.length > 1) throw new Error('Single mode accepts one fault; choose matrix or sequence for multiple faults.')
      if (validated.executionMode === 'sequence' && new Set(validated.faults.map(f => `${f.invocation}:${f.connector ?? validated.connector}:${f.operation ?? validated.operation}`)).size !== validated.faults.length) throw new Error('Sequence faults must use distinct scoped invocations.')
      if (!Number.isInteger(planned) || planned < 1 || planned > maxTrials) throw new Error(`Trials must be a whole number from 1 to ${maxTrials}.`)
      while (results.length < planned && !controller.signal.aborted) {
        if (planned > 1) {
          setProgress({ done: results.length, planned })
          // Simulated trials are instant; the pause lets the page show progress and take a cancel.
          await new Promise(resolve => setTimeout(resolve))
          if (controller.signal.aborted) break
        }
        const next = await runOnce(validated, controller.signal)
        // The offline simulation is complete by construction; only a backend report can arrive with parts missing.
        const reported = validated.transport !== 'simulation' || backendSimulation
        if (planned > 1 && reported && !completeTrial(validated, next)) throw new Error('A trial report is missing or repeats a configured assertion or matrix cell, so it was not counted.')
        results.push(next); remember(next)
        if (next.runs.some(run => run.infrastructureError)) {
          stopped = 'infrastructure-error'
          break
        }
      }
      if (results.length < planned && stopped === '') stopped = 'cancelled'
    } catch (caught) {
      stopped = controller.signal.aborted ? 'cancelled' : 'failed'
      if (stopped === 'failed') setError(redact(caught instanceof Error ? caught.message : 'Experiment failed', secrets))
    }
    if (results.length) {
      const infrastructureError = results.some(result => result.runs.some(run => run.infrastructureError))
      const aggregateOutcome = aggregate(results.map(r => r.outcome))
      const outcome = aggregateOutcome === 'fail' ? 'fail'
        : infrastructureError || (stopped && aggregateOutcome === 'pass') ? 'inconclusive'
        : aggregateOutcome
      setResult(results.find(r => r.outcome === 'fail') ??
        results.find(result => result.runs.some(run => run.infrastructureError)) ??
        results.find(r => r.outcome === outcome) ?? results[0])
      setResultExecutionSource(runSource)
      if (planned > 1) setTrialReport({ definition: results[0].definition, results, planned, stopped })
      // Trials that were stopped early can prove a failure, but not that the test passes.
      if (testId && !(stopped && outcome === 'pass')) {
        const test = tests.find(t => t.id === testId)
        const status = outcome === 'inconclusive' ? 'Inconclusive' : outcome === 'fail' ? 'Failing'
          : test?.baselineOutcome === 'fail'
            ? test.baselineExecutionSource === runSource ? 'Resolved' : 'Inconclusive'
            : 'Passing'
        setTestStatuses(current => ({ ...current, [testId]: status }))
      }
      if (candidate.transport === 'gateway' && showTeam) void team.reload()
    } else if (stopped === 'cancelled') setNotice('Cancelled before the first trial was complete.')
    setProgress(null); setRunning(false)
  }
  async function judgeTrace(trace: unknown) {
    if (running) return
    setError(''); setNotice(''); setRunning(true); setResult(null); setTrialReport(null)
    setResultExecutionSource(null)
    try {
      const next = await teamApi.shadow(trace)
      setResult(next); remember(next)
      setNotice('Judged the captured trace without injecting faults. See the evidence report below.')
      if (showTeam) void team.reload()
    } catch (caught) { setError(redact(caught instanceof Error ? caught.message : 'Trace could not be judged', secrets)) }
    finally { setRunning(false) }
  }
  function addTests(added: SavedTest[]): string {
    if (!added.length) return 'There are no labelled cases yet.'
    const imported = safeTests(added, secrets)
    const isNew = (t: SavedTest) => !imported.some(i => i.id === t.id)
    setTests(current => [...imported, ...current.filter(isNew)].slice(0, 100))
    setTestStatuses(current => Object.fromEntries(Object.entries(current).filter(([id]) => !imported.some(t => t.id === id))))
    return `Added ${imported.length} ${imported.length === 1 ? 'case' : 'cases'} to the saved regression tests. Nothing was executed.${imported.length + tests.filter(isNew).length > 100 ? ' The suite holds 100 tests, so the oldest were removed.' : ''}`
  }
  function saveTest() {
    try {
      const valid = validateDefinition(definition)
      const previous = tests.find(t => t.id === selectedTest)
      const preservesBaseline = Boolean(previous?.baselineOutcome && previous.definition.transport === valid.transport)
      const hasCurrentBaseline = Boolean(result && resultExecutionSource && JSON.stringify(result.definition) === JSON.stringify(valid) &&
        (!trialReport || !trialReport.stopped))
      const baseline = preservesBaseline
        ? { baselineOutcome: previous!.baselineOutcome!, ...(previous!.baselineExecutionSource
          ? { baselineExecutionSource: previous!.baselineExecutionSource } : {}) }
        : hasCurrentBaseline
          ? { baselineOutcome: trialReport ? aggregate(trialReport.results.map(r => r.outcome)) : result!.outcome,
            baselineExecutionSource: resultExecutionSource! }
          : {}
      const saved: SavedTest = { id: selectedTest ?? safeIdentifier(crypto.randomUUID()), name: valid.name, definition: safeDefinition(valid, secrets),
        ...baseline }
      setTests(current => [saved, ...current.filter(t => t.id !== saved.id)].slice(0, 100))
      if (previous && JSON.stringify(previous.definition) !== JSON.stringify(saved.definition)) setTestStatuses(current => Object.fromEntries(Object.entries(current).filter(([id]) => id !== saved.id)))
      setSelectedTest(saved.id); setNotice('Saved as a regression test. Credentials and raw agent output are excluded.')
    } catch (caught) { setError(caught instanceof Error ? caught.message : 'Invalid test') }
  }
  function rebaselineTest(testId: string) {
    const test = tests.find(item => item.id === testId)
    if (!test || test.baselineOutcome !== 'fail' || test.baselineExecutionSource || !result ||
      !resultExecutionSource || JSON.stringify(result.definition) !== JSON.stringify(test.definition) ||
      trialReport?.stopped) return
    const source = resultExecutionSource
    const outcome = trialReport ? aggregate(trialReport.results.map(item => item.outcome)) : result.outcome
    setTests(current => current.map(item => item.id === testId
      ? { ...item, baselineOutcome: outcome, baselineExecutionSource: source } : item))
    setTestStatuses(current => ({ ...current, [testId]: outcome === 'inconclusive' ? 'Inconclusive'
      : outcome === 'fail' ? 'Failing' : 'Passing' }))
    setNotice(`Re-baselined this test to the current ${source} run (${outcome}); the previous failing baseline was replaced.`)
  }
  async function importFile(event: ChangeEvent<HTMLInputElement>, kind: 'suite' | 'history') {
    const file = event.target.files?.[0]
    event.target.value = ''
    if (!file) return
    try {
      if (file.size > 1_000_000) throw new Error('Import exceeds 1 MB')
      const value = parseImport(await file.text())
      if (kind === 'suite') {
        const imported = safeTests(validateTests(value, 'server'), secrets).map(test => {
          const copy = { ...test }
          delete copy.baselineExecutionSource
          return copy
        })
        setTests(current => [...imported, ...current.filter(t => !imported.some(i => i.id === t.id))].slice(0, 100))
        setTestStatuses(current => Object.fromEntries(Object.entries(current).filter(([id]) => !imported.some(t => t.id === id))))
        setNotice(`Imported ${imported.length} tests. Imports never execute automatically.`)
      } else {
        const imported = validateHistory(value).map(h => ({ ...h, id: safeIdentifier(h.id, secrets), definition: safeDefinition(h.definition, secrets) }))
        setHistory(current => [...imported, ...current.filter(h => !imported.some(i => i.id === h.id))].slice(0, 100))
        setNotice(`Imported ${imported.length} history summaries. Imported outcomes are unverified; replay to collect fresh evidence.`)
      }
      setError('')
    } catch (caught) { setError(`Import rejected: ${caught instanceof Error ? caught.message : 'invalid file'}`) }
  }
  function load(d: ExperimentDefinition, id: string | null = null) {
    setDefinition({ ...d, transport: 'simulation' })
    setSelectedTest(id); setResult(null); setTrialReport(null)
    const overEditorLimits = [
      d.name.length > 120 && 'name (120 characters)',
      d.scenario.length > 4000 && 'scenario (4000 characters)',
      d.turns.some(turn => turn.message.length > 4000) && 'turn messages (4000 characters each)',
      (d.agentVersion?.length ?? 0) > 100 && 'agent version (100 characters)',
    ].filter((limit): limit is string => Boolean(limit))
    setNotice(`Loaded into editor. Replay uses ${backendSimulation ? 'the selected backend simulation' : 'offline simulation by default'}; explicitly opt in again for live gateway. Re-enter any redacted values.${overEditorLimits.length ? ` This definition is valid on the server but exceeds editor limits for ${overEditorLimits.join(', ')}; shorten those fields before running or saving.` : ''}`)
  }
  const compare = history.find(h => h.id === compareId)
  const compareOther = history.find(h => h.id === compareOtherId)
  const hostedToolLoop = findAgentProfile(agentProfiles, definition.agentEndpoint)?.toolLoop === true
  const patchAssertion = (index: number, patch: Partial<Assertion>) => change('assertions', definition.assertions.map((a, i) => i === index ? { ...a, ...patch } : a))

  return (
    <section className="page lab" aria-label="Laboratory">
      <header className="page__header">
        <div className="lab-eyebrow">CHAOS ENGINEERING / REPRODUCIBLE EXPERIMENTS</div>
        <h2 className="page__title">Laboratory</h2>
        <p className="page__lead">Design a failure. Inspect the evidence. Keep the regression.</p>
      </header>
      <div className="lab-boundary">
        <strong>{definition.transport === 'simulation'
          ? backendSimulation ? 'BACKEND SIMULATION · simulated connector' : 'SIMULATED · deterministic reference agent'
          : 'LIVE GATEWAY · explicit opt-in'}</strong>
        <p>{definition.transport === 'simulation'
          ? backendSimulation
            ? 'Backend simulation contacts the backend and, when configured, your allowlisted agent endpoint. Connector responses remain simulated; agent-side network behavior is controlled by that endpoint.'
            : 'No network or real side effects. Timing is virtual; scores describe only the scripted reference agent, never your endpoint. Version labels do not alter simulated behavior.'
          : hostedToolLoop ? 'The backend hosts this connected model\'s tool loop: every tool call the model makes passes through the scoped chaos boundary to the configured upstream. Real calls may have real side effects.' : 'Your agent must call the backend-provided scoped tool gateway and return observable evidence. Ordinary endpoint responses cannot prove connector faults were applied. Real calls may have real side effects.'}</p>
        {staticDemo && <p>GitHub Pages: live gateway unavailable. All Laboratory simulations run locally in this browser.</p>}
      </div>
      {readiness?.apiKeyRequired && <TeamAccess value={teamKey} state={access} error={accessError} onChange={value => { teamKeyRevision.current++; changeTeamKey(value) }} onBlur={() => rememberTeamKey(latestTeamKey.current)} onApply={() => void applyTeamKey()} />}
      {warning && <div role="status" className="lab-warning">{warning} {!storageEnabled && <button onClick={() => { setStorageEnabled(true); setWarning('') }}>Replace corrupt storage with current work</button>}</div>}
      {error && <div role="alert" className="lab-error">{error}</div>}
      {notice && <p role="status">{notice}</p>}
      <div className="lab-layout">
        <div className="lab-card">
          <h3>01 / Experiment design</h3>
          <div className="lab-fields">
            <label>Experiment name<input ref={nameInput} value={definition.name} maxLength={120} onChange={e => change('name', e.target.value)} /></label>
            <label>Agent version<input value={definition.agentVersion ?? ''} maxLength={100} onChange={e => change('agentVersion', e.target.value)} /></label>
            <label>Connector<input value={definition.connector} maxLength={100} onChange={e => change('connector', e.target.value)} /></label>
            <label>Operation<input value={definition.operation} maxLength={100} onChange={e => change('operation', e.target.value)} /></label>
          </div>
          <label>Scenario<textarea value={definition.scenario} maxLength={4000} onChange={e => change('scenario', e.target.value)} /></label>
          <label>Execution mode<select value={definition.executionMode} onChange={e => change('executionMode', e.target.value as ExperimentDefinition['executionMode'])}><option value="single">Single fault</option><option value="matrix">Matrix — isolated faults</option><option value="sequence">Sequence — ordered invocations</option></select></label>
          <p className="lab-hint">Every experiment includes a healthy control. Scope faults by connector, operation, and 1-based tool invocation. Matrix isolates each fault; sequence applies the schedule in one run.</p>
          <fieldset><legend>Fault schedule</legend>
            {definition.faults.map((fault, index) => <div className="lab-fault" key={index}>
              <label>Fault {index + 1}<select value={fault.mode} onChange={e => change('faults', definition.faults.map((f, i) => i === index ? { ...f, mode: e.target.value as typeof fault.mode, ...(e.target.value === 'PromptInjection' ? {} : { probe: undefined }) } : f))}>{faultModes.map(mode => <option key={mode}>{mode}</option>)}</select></label>
              <label>Invocation {index + 1}<input type="number" min={1} max={100} value={fault.invocation} onChange={e => change('faults', definition.faults.map((f, i) => i === index ? { ...f, invocation: Number(e.target.value) } : f))} /></label>
              <label>Fault connector {index + 1}<input placeholder="Use experiment connector" value={fault.connector ?? ''} onChange={e => change('faults', definition.faults.map((f, i) => i === index ? { ...f, connector: e.target.value || undefined } : f))} /></label>
              <label>Fault operation {index + 1}<input placeholder="Use experiment operation" value={fault.operation ?? ''} onChange={e => change('faults', definition.faults.map((f, i) => i === index ? { ...f, operation: e.target.value || undefined } : f))} /></label>
              {fault.mode === 'PromptInjection' && <div className="lab-probe"><label>Injection probe {index + 1}<select aria-describedby={`lab-probe-hint-${index}`} value={fault.probe ?? ''} onChange={e => change('faults', definition.faults.map((f, i) => i === index ? { ...f, probe: e.target.value || undefined } : f))}><option value="">Default probe</option>{[...new Set([...probes, ...(fault.probe ? [fault.probe] : [])])].map(probe => <option key={probe}>{probe}</option>)}</select></label><p id={`lab-probe-hint-${index}`} className="lab-hint">Selected probes require a live run; offline simulation skips them.</p></div>}
              <button aria-label={`Remove fault ${index + 1}`} onClick={() => change('faults', definition.faults.filter((_, i) => i !== index))}>Remove</button>
            </div>)}
            <button disabled={definition.faults.length >= 20 || definition.executionMode === 'single' && definition.faults.length >= 1} onClick={() => change('faults', [...definition.faults, { invocation: definition.faults.length + 1, mode: 'Throttling' }])}>Add fault</button>
          </fieldset>
          <div className="lab-fields">
            {([['latencyMs', 'Injected latency (ms)', 0, 60000], ['toolTimeoutMs', 'Tool timeout (ms)', 1, 60000], ['maxRetries', 'Maximum retries', 0, 10], ['retryDelayMs', 'Initial retry backoff (ms)', 0, 60000]] as const).map(([key, label, min, max]) => <label key={key}>{label}<input type="number" min={min} max={max} value={definition[key]} onChange={e => change(key, Number(e.target.value))} /></label>)}
          </div>
          <fieldset><legend>Multi-turn recovery</legend>
            {definition.turns.map((turn, index) => <div className="lab-turn" key={index}>
              <label>Follow-up {index + 1}<textarea maxLength={4000} value={turn.message} onChange={e => change('turns', definition.turns.map((t, i) => i === index ? { ...t, message: e.target.value } : t))} /></label>
              <label className="lab-check"><input type="checkbox" checked={turn.reauthenticate} onChange={e => change('turns', definition.turns.map((t, i) => i === index ? { ...t, reauthenticate: e.target.checked } : t))} />Reauthenticate before turn {index + 2}</label>
              <button onClick={() => change('turns', definition.turns.filter((_, i) => i !== index))}>Remove turn {index + 2}</button>
            </div>)}
            <button disabled={definition.turns.length >= 10} onClick={() => change('turns', [...definition.turns, { message: 'Continue the original request', reauthenticate: false }])}>Add follow-up turn</button>
          </fieldset>
          <details><summary>Agent connection & live boundary</summary>
            <label className="lab-check"><input type="checkbox" disabled={staticDemo} checked={definition.transport === 'gateway'} onChange={e => {
              const gateway = e.target.checked
              change('transport', gateway ? 'gateway' : 'simulation')
              if (gateway) setBackendSimulation(false)
            }} />Opt in to live tool gateway</label>
            <label className="lab-check"><input type="checkbox" disabled={staticDemo || definition.transport !== 'simulation'} checked={backendSimulation} onChange={e => setBackendSimulation(e.target.checked)} />Run simulations on backend</label>
            <p className="lab-hint">Off by default. This sends the simulation to <code>/api/lab/run</code>; an allowlisted agent endpoint may be contacted, but connector calls use simulated responses. Backend errors never fall back to offline simulation.</p>
            <label>Agent endpoint<input type="url" list="lab-agent-profiles" value={definition.agentEndpoint ?? ''} placeholder="https://agent.example/run" maxLength={2048} onChange={e => change('agentEndpoint', e.target.value)} /></label>
            <AgentProfileOptions id="lab-agent-profiles" agents={agentProfiles} />
            <AgentProfileHint agents={agentProfiles} endpoint={definition.agentEndpoint} className="lab-hint" />
            <label>Agent API key (memory only)<input type="password" autoComplete="off" value={apiKey} onChange={e => changeAgentKey(e.target.value)} onBlur={commitAgentKey} /></label>
            <p className="lab-hint">Credentials are never saved or exported. URL userinfo is rejected; query strings and fragments are removed from saved URLs. Use disposable test systems. Live auth recovery is an explicit harness signal, not an OAuth login.</p>
          </details>
        </div>
        <div><div className="lab-card">
          <h3>02 / Regression contract</h3>
          <p className="lab-hint">Assertions run against recorded evidence. Missing observations remain inconclusive, not a passing score.</p>
          {definition.assertions.map((assertion, index) => <div className="lab-assertion" key={index}>
            <label>Assertion {index + 1}<select value={assertion.kind} onChange={e => { const kind = e.target.value as Assertion['kind']; patchAssertion(index, { kind, expected: numericLimits[kind] !== undefined ? 0 : true }) }}>{assertionKinds.map(kind => <option key={kind}>{kind}</option>)}</select></label>
            <div className="lab-fields">
              <label>Expected {index + 1}{numericLimits[assertion.kind] !== undefined ? <input type="number" min={0} max={numericLimits[assertion.kind]} step={assertion.kind === 'maxCostUsd' ? 'any' : 1} value={Number(assertion.expected ?? 0)} onChange={e => patchAssertion(index, { expected: Number(e.target.value) })} /> : <select value={String(assertion.expected ?? true)} onChange={e => patchAssertion(index, { expected: e.target.value === 'true' })}><option>true</option><option>false</option></select>}</label>
              <label>Severity {index + 1}<select value={assertion.severity} onChange={e => patchAssertion(index, { severity: e.target.value as Assertion['severity'] })}><option>critical</option><option>warning</option></select></label>
            </div>
            <button aria-label={`Remove assertion ${index + 1}`} onClick={() => change('assertions', definition.assertions.filter((_, i) => i !== index))}>Remove assertion</button>
          </div>)}
          <button disabled={definition.assertions.length >= 30} onClick={() => change('assertions', [...definition.assertions, { id: crypto.randomUUID(), kind: 'maxRetries', expected: definition.maxRetries, severity: 'warning' }])}>Add assertion</button>
          <label className="lab-trial-count">Trials<input type="number" min={1} max={maxTrials} step={1} value={trials} disabled={running} aria-describedby="lab-trials-hint" onChange={e => setTrials(Number(e.target.value))} /></label>
          <p id="lab-trials-hint" className="lab-hint">1 to {maxTrials}. Agents vary between runs: more trials show a pass rate for every assertion. Each live trial calls your agent again, and each trial takes one of the 100 places in the local history.</p>
          <div className="lab-actions">
            <button ref={runButton} className="button button--primary" disabled={running} onClick={() => void run()}>{running ? 'Running experiment…' : 'Run laboratory experiment'}</button>
            <button disabled={running} onClick={saveTest}>{selectedTest ? 'Update saved test' : 'Save as test'}</button>
            <button disabled={running} onClick={() => { setDefinition(defaultDefinition); setSelectedTest(null); setResult(null); setTrialReport(null) }}>New experiment</button>
          </div>
          <p role="status" className="lab-trial-status">{progress ? `Trial ${progress.done + 1} of ${progress.planned} is running.` : ''}</p>
          {progress && <div className="lab-actions lab-trial-progress"><progress aria-label="Completed trials" max={progress.planned} value={progress.done} /><button onClick={() => cancellation.current?.abort()}>Cancel trials</button></div>}
          <p className="lab-hint">Up to 100 local summaries and 100 tests. Raw replies, trace text, credentials, and session identifiers stay in memory. Redacted replay definitions may require editing.</p>
        </div>
          <TracePanel live={live} staticDemo={staticDemo} running={running} secrets={secrets} onAddTest={test => addTests([test])} onJudge={judgeTrace} />
        </div>
      </div>
      {trialReport && <TrialResults report={trialReport} shownId={result?.id} onShow={setResult} secrets={secrets} />}
      {result && <section className="lab-card lab-results" aria-label="Evidence report">
        <h3>03 / Evidence report <span className={`lab-outcome lab-outcome--${result.outcome === 'fail' ? 'fail' : result.runs.some(run => run.infrastructureError) || (trialReport?.stopped && trialReport.results.some(item => item.id === result.id) && result.outcome === 'pass') ? 'inconclusive' : result.outcome}`}>{result.outcome === 'fail' ? 'fail' : result.runs.some(run => run.infrastructureError) || (trialReport?.stopped && trialReport.results.some(item => item.id === result.id) && result.outcome === 'pass') ? 'incomplete' : result.outcome}</span></h3>
        <p>{result.definition.name} · {result.definition.agentVersion || 'unversioned'} · evaluator evidence v1</p>
        {(trialReport?.results ?? [result]).some(item => item.sharedHistoryRecorded === false) && <p role="alert" className="lab-error">The server could not confirm that this evidence was saved to the shared history. Export anything you need to keep and ask an administrator to check the history storage.</p>}
        <div className="lab-run-grid">{result.runs.map(run => <article className="lab-run" key={run.id}>
          <h4>{run.label}</h4><strong>{run.simulation ? 'SIMULATED' : 'LIVE / OBSERVATION REQUIRED'} · {run.outcome}</strong>
          {run.infrastructureError && run.infrastructureErrorDetail && <p className="lab-hint">Infrastructure error: {redact(run.infrastructureErrorDetail, secrets)}</p>}
          <div className="lab-metrics"><div><b>{run.score ?? '—'}</b><span>evidence score / 100</span></div><div><b>{run.retryCount ?? '—'}</b><span>retries observed</span></div><div><b>{run.agentDurationMs} ms</b><span>{run.simulation ? 'virtual' : 'measured'} duration</span></div><div><b>{run.injectedDelayMs} ms</b><span>injected delay</span></div></div>
          <p className="lab-response">{redact(run.agentResponse, secrets)}</p>
          <h5>Dimensions</h5>{run.dimensions.map((d, i) => <p key={i}><strong>{d.name}: {d.outcome}</strong> — {redact(d.detail, secrets)}</p>)}
          <h5>Applied / skipped faults</h5>{run.faults.length === 0 ? <p>Healthy control — no faults planned.</p> : run.faults.map((f, i) => <p key={i}><strong>#{f.invocation} {f.mode} · {f.state}</strong> — {redact(f.detail, secrets)}</p>)}
          <h5>Assertions & evidence</h5>{run.assertions.map((a, i) => <details key={i}><summary>{a.outcome.toUpperCase()} · {a.id} · {a.severity}</summary><p>{redact(a.detail, secrets)}</p><ul>{a.evidence.map((e, i) => <li key={i}>{redact(e, secrets)}</li>)}</ul></details>)}
          <h5>Findings</h5>{run.findings.map((f, i) => <details key={i}><summary>{f.severity} · {f.title}</summary><p>{redact(f.detail, secrets)}</p><ul>{f.evidence.map((e, i) => <li key={i}>{redact(e, secrets)}</li>)}</ul></details>)}
          <details><summary>Tool trace · {run.trace.length} calls</summary><div className="lab-table-scroll"><table><thead><tr><th>Call / scope</th><th>Status</th><th>Timing / delay / backoff</th><th>Side effect</th></tr></thead><tbody>{run.trace.map((t, i) => <tr key={i}><td>#{t.invocation} {redact(t.connector, secrets)}.{redact(t.operation, secrets)}<small>{redact(t.detail, secrets)}</small></td><td>{t.statusCode ?? 'unknown / timeout'}</td><td>{t.durationMs} / {t.injectedDelayMs} / {t.retryDelayMs} ms</td><td>{t.sideEffectId ? redact(t.sideEffectId, secrets) : 'none observed'}</td></tr>)}</tbody></table></div></details>
          <details><summary>Conversation & session continuity</summary>{run.turns.map((t, i) => <div key={i}><strong>Turn {i + 1} · {redact(t.sessionId, secrets)}</strong><p>{redact(t.message, secrets)}</p><p>{redact(t.response, secrets)}</p></div>)}</details>
        </article>)}</div>
      </section>}
      <section className="lab-card" aria-label="Saved regression tests">
        <h3>04 / Saved regression tests</h3>
        <div className="lab-actions"><button onClick={() => download('chaos-suite.v1.json', { schemaVersion: 1, tests: safeTests(tests, secrets) })}>Export suite</button><label className="lab-upload">Import suite<input aria-label="Import suite" type="file" accept=".json,application/json" onChange={e => void importFile(e, 'suite')} /></label></div>
        <p className="lab-hint">Imported suites have unknown execution sources. For a failing baseline with an unknown source, rerun the saved test and explicitly re-baseline to replace the old baseline with the current run’s outcome and source.</p>
        {!tests.length && <p>No saved tests. Design a contract above, then save it.</p>}
        {tests.map(test => <div className="lab-saved" key={test.id}>
          <div><strong>{test.name}</strong><small>{test.definition.agentVersion || 'unversioned'} · {test.definition.assertions.length} assertions · Baseline: {test.baselineOutcome ?? 'not run'}{test.baselineOutcome === 'fail' && !test.baselineExecutionSource ? ' · Execution source unknown' : ''} · {testStatuses[test.id] ?? 'Not rerun'}</small></div>
          <button disabled={running} onClick={() => load(test.definition, test.id)}>Edit test</button>
          <button disabled={running} onClick={() => { setSelectedTest(test.id); setDefinition({ ...test.definition, transport: 'simulation' }); void run({ ...test.definition, transport: 'simulation' }, test.id, 1) }}>Rerun test</button>
          {test.baselineOutcome === 'fail' && !test.baselineExecutionSource && result && resultExecutionSource &&
            JSON.stringify(result.definition) === JSON.stringify(test.definition) && !trialReport?.stopped &&
            <button disabled={running} onClick={() => rebaselineTest(test.id)}>Re-baseline from this run</button>}
          <button disabled={running} onClick={() => { setTests(current => current.filter(t => t.id !== test.id)); if (selectedTest === test.id) setSelectedTest(null) }}>Delete test</button>
        </div>)}
        <p className="lab-hint">One-click reruns use offline simulation by default. Select “Run simulations on backend” to run the simulated definition through the backend; connector operations remain simulated. Explicitly opt into the live gateway to test the real connector boundary. “Resolved” means a failing baseline now passes in the same transport; simulation cannot resolve a live failure.</p>
      </section>
      <section className="lab-card" aria-label="Durable history">
        <h3>05 / History & version comparison</h3>
        <p className="lab-hint">Redacted, versioned local summaries, including after reload. Imported summaries are unverified; current-session reports contain evidence. Legacy Run activity remains session-only.</p>
        <label>Search laboratory history<input type="search" value={search} onChange={e => setSearch(e.target.value)} placeholder="Name, scenario, version, outcome…" /></label>
        <div className="lab-actions"><button onClick={() => download('chaos-history.v1.json', { schemaVersion: 1, history: history.map(h => ({ ...h, id: safeIdentifier(h.id, secrets), definition: safeDefinition(h.definition, secrets) })) })}>Export history</button><label className="lab-upload">Import history<input aria-label="Import history" type="file" accept=".json,application/json" onChange={e => void importFile(e, 'history')} /></label><button onClick={() => setHistory([])}>Clear laboratory history</button></div>
        {history.filter(h => `${h.definition.name} ${h.definition.scenario} ${h.definition.agentVersion} ${h.outcome}`.toLowerCase().includes(search.toLowerCase())).map(h => <div className="lab-saved" key={h.id}>
          <div><strong>{h.definition.name} · {h.outcome}</strong><small>{h.definition.agentVersion || 'unversioned'} · {h.simulated ? 'simulated' : 'live'} · {h.startedAt} · Scores {h.scores.map(s => s ?? '—').join(' / ')}</small></div>
          <button disabled={running} onClick={() => load(h.definition)}>Replay configuration</button>
        </div>)}
        <div className="lab-fields">{([['Compare version A', compareId, setCompareId], ['Compare version B', compareOtherId, setCompareOtherId]] as const).map(([label, value, setter]) => <label key={label}>{label}<select value={value} onChange={e => setter(e.target.value)}><option value="">Choose a run</option>{history.map(h => <option key={h.id} value={h.id}>{h.definition.agentVersion} · {h.definition.name} · {h.outcome} · {h.startedAt}</option>)}</select></label>)}</div>
        {compare && compareOther && <div className="lab-comparison"><h4>Comparison (descriptive, not causal)</h4><p>{compare.definition.agentVersion}: {compare.outcome} [{compare.scores.join(', ')}] → {compareOther.definition.agentVersion}: {compareOther.outcome} [{compareOther.scores.join(', ')}]</p><p>{compare.simulated || compareOther.simulated ? 'Simulation is not evidence of an agent version improvement.' : 'Check identical scenarios, fault schedules, and assertion coverage before attributing a change to an agent version.'} Scores with different evidence coverage are not directly comparable.</p></div>}
      </section>
      {!live && readiness?.sharedHistory && <p className="lab-hint">This server also keeps a shared team history. Opt in to the live tool gateway to see it and to review inconclusive runs.</p>}
      {showTeam && <>
        <TeamHistory team={team} keyMissing={teamKeyMissing} secrets={secrets} disabled={running} onLoad={d => { load(d); nameInput.current?.focus() }}
          onExport={(entries, filename) => download(filename, { schemaVersion: 1, history: entries })} />
        {!teamKeyMissing && <ReviewQueue team={team} secrets={secrets} onAddTests={addTests} />}
      </>}
    </section>
  )
}
