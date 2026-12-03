import { describeAgentProfile, findAgentProfile } from '../api'
import type { AgentProfileInfo } from '../api'

/** Suggests ready, host-configured agent endpoints to an endpoint input that sets `list={id}`. */
export function AgentProfileOptions({ id, agents }: { id: string; agents: AgentProfileInfo[] }) {
  return (
    <datalist id={id}>
      {agents
        .filter((agent) => agent.ready)
        .map((agent) => (
          <option key={agent.endpoint} value={agent.endpoint} label={agent.name} />
        ))}
    </datalist>
  )
}

/** Explains how the backend reaches the endpoint when it belongs to a connected agent. */
export function AgentProfileHint({
  agents,
  endpoint,
  className = 'page__hint',
}: {
  agents: AgentProfileInfo[]
  endpoint: string | undefined
  className?: string
}) {
  const agent = findAgentProfile(agents, endpoint)
  if (!agent) return null
  return (
    <p className={className} role="note">
      {agent.ready
        ? `Connected agent ${agent.name}: ${describeAgentProfile(agent)}.`
        : `Connected agent ${agent.name} needs backend configuration: ${agent.errors.join(' ')}`}
    </p>
  )
}
