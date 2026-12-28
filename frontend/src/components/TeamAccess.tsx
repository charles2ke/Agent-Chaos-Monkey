export type AccessState = 'unset' | 'checking' | 'accepted' | 'rejected'

/** Asks for the key of this server. The credential of the agent under test has its own field in the agent connection. */
export function TeamAccess({ value, state, error, onChange, onBlur, onApply }: {
  value: string; state: AccessState; error: string; onChange: (value: string) => void; onBlur: () => void; onApply: () => void
}) {
  let statusText = 'Sent as the X-Api-Key header with every request of this page. Never saved or exported; a reload forgets it.'
  if (state === 'accepted') statusText = value ? 'Key accepted.' : 'Server authentication accepted; no team access key is needed.'
  return (
    <form className="lab-card lab-access" aria-label="Team access" onSubmit={event => { event.preventDefault(); onApply() }}>
      <h3>Team access</h3>
      <p className="lab-hint">This Chaos Monkey server asks for a key. It decides who you are and what you may change here. It is not the agent API key, which is the credential of the agent under test.</p>
      <div className="lab-access__row">
        <label>Team access key (memory only)<input type="password" autoComplete="off" required value={value} onChange={event => onChange(event.target.value)} onBlur={onBlur} /></label>
        <button type="submit" disabled={state === 'checking'}>{state === 'checking' ? 'Checking key…' : 'Use key'}</button>
      </div>
      {state === 'rejected' && <p role="alert" className="lab-error">{error}</p>}
      <p role="status" className="lab-hint">{statusText}</p>
    </form>
  )
}
