import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from './api'
import { redact } from './lab'
import { appendTeamHistory, teamApi } from './teamLab'
import type { TeamHistory } from './teamLab'

export interface TeamState {
  history: TeamHistory | null; loading: boolean; loadingMore: boolean; error: string
  reload: () => Promise<boolean>; loadMore: () => Promise<void>
}

const describe = (caught: unknown) => caught instanceof Error ? caught.message : 'Request failed'

const nothing = { history: null, error: '' }

/** Loads the shared history while `enabled`, and again on demand. */
export function useTeamHistory(enabled: boolean): TeamState {
  const [state, setState] = useState<Pick<TeamState, 'history' | 'error'>>(nothing)
  const [refreshing, setRefreshing] = useState(false)
  const [loadingMore, setLoadingMore] = useState(false)
  const latest = useRef(0)
  const currentHistory = useRef<TeamHistory | null>(null)
  const inFlight = useRef(false)
  const pendingReload = useRef<{ resolve: (value: boolean | PromiseLike<boolean>) => void } | null>(null)
  const store = useCallback((history: TeamHistory | null, error: string) => {
    currentHistory.current = history
    setState({ history, error })
  }, [])
  const fail = useCallback((caught: unknown) => {
    const denied = caught instanceof ApiError && [401, 403].includes(caught.status)
    if (denied) currentHistory.current = null
    setState(current => ({ history: denied ? null : current.history, error: describe(caught) }))
  }, [])
  // The next key can belong to someone else, so nothing this caller could read stays on the page.
  const clear = useCallback(() => {
    latest.current++
    pendingReload.current?.resolve(false)
    pendingReload.current = null
    currentHistory.current = null
    inFlight.current = false
    setRefreshing(false)
    setLoadingMore(false)
    setState(nothing)
  }, [])
  const reload = useCallback(() => {
    inFlight.current = true
    const request = ++latest.current
    setRefreshing(true)
    setLoadingMore(false)
    setState(current => ({ ...current, error: '' }))
    let resolve!: (value: boolean | PromiseLike<boolean>) => void
    const result = new Promise<boolean>(done => { resolve = done })
    // A caller whose refresh is superseded should receive the newest refresh's outcome.
    pendingReload.current?.resolve(result)
    pendingReload.current = { resolve }
    void (async () => {
      try {
        const history = await teamApi.history()
        if (request !== latest.current) return
        store(history, '')
        resolve(true)
      } catch (caught) {
        if (request !== latest.current) return
        fail(caught)
        resolve(false)
      } finally {
        if (request === latest.current) {
          pendingReload.current = null
          inFlight.current = false
          setRefreshing(false)
        }
      }
    })()
    return result
  }, [fail, store])
  const loadMore = useCallback(async () => {
    const current = currentHistory.current
    if (inFlight.current || !current || current.nextCursor === null) return
    inFlight.current = true
    const request = ++latest.current
    const cursor = current.nextCursor
    setLoadingMore(true)
    setState(previous => ({ ...previous, error: '' }))
    try {
      const page = await teamApi.history(cursor)
      if (request === latest.current) store(appendTeamHistory(current, page, cursor), '')
    } catch (caught) {
      if (request === latest.current) fail(caught)
    } finally {
      if (request === latest.current) {
        inFlight.current = false
        setLoadingMore(false)
      }
    }
  }, [fail, store])
  useEffect(() => {
    if (!enabled) return
    let active = true
    const request = ++latest.current
    void teamApi.history().then(
      history => { if (active && request === latest.current) store(history, '') },
      caught => { if (active && request === latest.current) fail(caught) },
    )
    return () => { active = false; clear() }
  }, [enabled, clear, fail, store])
  return { ...state, loading: refreshing || enabled && !state.history && !state.error, loadingMore, reload, loadMore }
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
      const hadOlderPages = changesHistory && (team.history?.pagesLoaded ?? 1) > 1
      const refreshed = changesHistory ? await team.reload() : true
      const refreshNote = hadOlderPages && refreshed
        ? ' The view has reset to the newest page; load older records again as needed.'
        : changesHistory && !refreshed ? ' Refresh failed; see the error for details.' : ''
      setMessage(`${done}${refreshNote}`)
      if (changesHistory) heading.current?.focus()
    } catch (caught) { setError(redact(describe(caught), secrets)) }
    finally { setBusy(false) }
  }
  return { heading, busy, message, error, act }
}
