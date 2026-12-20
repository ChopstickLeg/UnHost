import { agentPath } from './cluster'

export interface RemoteTarget {
  agent: string
  swarm: string
}

export type SwarmTarget = string | RemoteTarget

export function swarmRequest(target: SwarmTarget) {
  return typeof target === 'string'
    ? { prefix: '', swarmId: target }
    : { prefix: agentPath(target.agent) + '/', swarmId: target.swarm }
}

export function workspaceLink(target: SwarmTarget, page: 'dashboard' | 'routes', app?: string) {
  const query = app ? { app } : {}
  if (typeof target === 'string') return { name: page, query }
  return { name: 'remote-' + page, params: { agent: target.agent, swarm: target.swarm }, query }
}
