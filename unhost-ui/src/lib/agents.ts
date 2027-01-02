import { agentPath, clusterRequest } from './cluster'

export interface Agent {
  clusterId: string
  label: string | null
  hostname: string
  agentVersion: string
  connected: boolean
  revoked: boolean
}

export interface Enrollment {
  token: string
  clusterId: string
  expiresAt: string
  caFingerprintSha256: string
  caCertificateBase64: string
  internalRegistryLocalPort?: number
}

export async function listAgents(): Promise<Agent[]> {
  const response = await clusterRequest('agents', { cache: 'no-store' })
  const agents = await response.json()
  if (!Array.isArray(agents) || !agents.every(agent =>
    agent && typeof agent.clusterId === 'string' && agent.clusterId &&
    typeof agent.connected === 'boolean' && typeof agent.revoked === 'boolean' &&
    typeof agent.hostname === 'string' && typeof agent.agentVersion === 'string' &&
    (agent.label === null || typeof agent.label === 'string'))) {
    throw new Error('UnHost returned an unexpected agent list.')
  }
  return agents
}

export async function enroll(label: string, controlPlaneUrl?: string): Promise<Enrollment> {
  const response = await clusterRequest('agents/tokens', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      label: label.trim() || null,
      controlPlaneUrl: controlPlaneUrl?.trim() || null,
    }),
  })
  const data = await response.json()
  if (!data || ![data.token, data.clusterId, data.caFingerprintSha256, data.caCertificateBase64, data.expiresAt]
    .every(value => typeof value === 'string' && value) || !Number.isFinite(Date.parse(data.expiresAt))) {
    throw new Error('UnHost returned an invalid enrollment token.')
  }
  return data
}

export async function ping(id: string): Promise<number> {
  const response = await clusterRequest(`${agentPath(id)}/ping`, { method: 'POST' })
  const data = await response.json()
  if (typeof data?.roundTripMs !== 'number') throw new Error('Invalid ping response.')
  return data.roundTripMs
}

export async function revoke(id: string) {
  await clusterRequest(`${agentPath(id)}/revoke`, { method: 'POST' })
}

export async function removeRevoked(id: string) {
  await clusterRequest(agentPath(id), { method: 'DELETE' })
}

export interface AgentPkiAgentConvergence {
  clusterId: string
  label: string | null
  hostname: string
  connected: boolean
  supportsTrustBundleSync: boolean
  hasStagedCa: boolean
  usingActiveCa: boolean
  certificateExpiresAt: string
}

export interface AgentPkiStatus {
  rotationPhase: 'steady' | 'staged' | 'transitioning'
  activeCaFingerprintSha256: string
  activeCaExpiresAt: string
  nextCaFingerprintSha256: string | null
  nextCaExpiresAt: string | null
  previousCaFingerprintSha256: string | null
  previousCaExpiresAt: string | null
  serverCertificateSerial: string
  serverCertificateExpiresAt: string
  serverCertificateSans: string[]
  readyToPromote: boolean
  readyToRetire: boolean
  agents: AgentPkiAgentConvergence[]
}

function parsePkiStatus(data: unknown): AgentPkiStatus {
  const status = data as Partial<AgentPkiStatus> | null
  if (!status ||
    (status.rotationPhase !== 'steady' && status.rotationPhase !== 'staged' && status.rotationPhase !== 'transitioning') ||
    typeof status.activeCaFingerprintSha256 !== 'string' || !status.activeCaFingerprintSha256 ||
    typeof status.activeCaExpiresAt !== 'string' || !Number.isFinite(Date.parse(status.activeCaExpiresAt)) ||
    typeof status.serverCertificateSerial !== 'string' || !status.serverCertificateSerial ||
    typeof status.serverCertificateExpiresAt !== 'string' || !Number.isFinite(Date.parse(status.serverCertificateExpiresAt)) ||
    !Array.isArray(status.serverCertificateSans) ||
    typeof status.readyToPromote !== 'boolean' ||
    typeof status.readyToRetire !== 'boolean' ||
    !Array.isArray(status.agents)) {
    throw new Error('UnHost returned an unexpected agent PKI status.')
  }
  return status as AgentPkiStatus
}

export async function getAgentPkiStatus(): Promise<AgentPkiStatus> {
  const response = await clusterRequest('agents/pki', { cache: 'no-store' })
  return parsePkiStatus(await response.json())
}

export async function renewServerCertificate(): Promise<AgentPkiStatus> {
  const response = await clusterRequest('agents/pki/server-certificate/renew', { method: 'POST' })
  return parsePkiStatus(await response.json())
}

export async function stageNextCa(): Promise<AgentPkiStatus> {
  const response = await clusterRequest('agents/pki/ca/stage', { method: 'POST' })
  return parsePkiStatus(await response.json())
}

export async function promoteNextCa(force = false): Promise<AgentPkiStatus> {
  const response = await clusterRequest('agents/pki/ca/promote', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ force }),
  })
  return parsePkiStatus(await response.json())
}

export async function retirePreviousCa(force = false): Promise<AgentPkiStatus> {
  const response = await clusterRequest('agents/pki/ca/retire', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ force }),
  })
  return parsePkiStatus(await response.json())
}

export async function setupIngress(id: string, swarmId?: string | null) {
  const query = swarmId ? `?swarmId=${encodeURIComponent(swarmId)}` : ''
  await clusterRequest(`${agentPath(id)}/ingress/setup${query}`, { method: 'POST' })
}
