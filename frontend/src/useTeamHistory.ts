import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from './api'
import { redact } from './lab'
import { teamApi } from './teamLab'
import type { TeamHistory } from './teamLab'

export interface TeamState { history: TeamHistory | null; loading: boolean; error: string; reload: () => Promise<void> }

const describe = (caught: unknown) => caught instanceof Error ? caught.message : 'Request failed'

const nothing = { history: null, error: '' }

/** Loads the shared history while `enabled`, and again on demand. */
export function useTeamHistory(enabled: boolean): TeamState {
  const [state, setState] = useState<Pick<TeamState, 'history' | 'error'>>(nothing)
  const [refreshing, setRefreshing] = useState(false)
  const latest = useRef(0)
  const load = useCallback((): Promise<void> => {
    const request = ++latest.current
    return teamApi.history().then(
      history => { if (request === latest.current) setState({ history, error: '' }) },
      caught => {
        const denied = caught instanceof ApiError && [401, 403].includes(caught.status)
        if (request === latest.current) setState(current => ({ history: denied ? null : current.history, error: describe(caught) }))
      })
  }, [])
  // The next key can belong to someone else, so nothing this caller could read stays on the page.
  const clear = useCallback(() => { latest.current++; setState(nothing) }, [])
  const reload = useCallback(async () => {
    setRefreshing(true)
    await load()
    setRefreshing(false)
  }, [load])
  useEffect(() => {
    if (!enabled) return
    void load()
    return clear
  }, [enabled, load, clear])
  return { ...state, loading: refreshing || enabled && !state.history && !state.error, reload }
}

/** Runs one change to the shared history, reloads it, and moves the focus to the heading because the used button may be gone. */
export function useTeamAction(team: TeamState, secrets: string[]) {
  const heading = useRef<HTMLHeadingElement>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  async function act(action: () => Promise<string>, changesHistory = true) {
    setBusy(true); setMessage(''); setError('')
    try {
      const done = await action()
      if (changesHistory) await team.reload()
      setMessage(done)
      if (changesHistory) heading.current?.focus()
    } catch (caught) { setError(redact(describe(caught), secrets)) }
    finally { setBusy(false) }
  }
  return { heading, busy, message, error, act }
}
