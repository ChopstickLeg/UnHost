import { request } from './auth'

export interface RegistryCredential {
  id: string
  name: string
  serverAddress: string
  username: string
  createdAt: number
  updatedAt: number
  applicationCount?: number
  verified?: boolean | null
  validationMessage?: string | null
}

export interface CreateRegistryCredentialInput {
  name: string
  serverAddress: string
  username: string
  secret: string
}

export interface UpdateRegistryCredentialInput {
  name: string
  serverAddress: string
  username: string
  secret?: string
}

export interface RegistryValidationResult {
  valid: boolean
  message: string
  verified?: boolean
}

export interface InternalRegistryAgentAccess {
  clusterId: string
  label: string | null
  hostname: string
  connected: boolean
  registryProxyEnabled: boolean
  registryProxyPort: number | null
  accessible: boolean
  accessMode: string
  note: string | null
}

export interface InternalRegistryStatus {
  enabled: boolean
  provisioned: boolean
  running: boolean
  healthy: boolean
  state: string
  error: string | null
  localPort: number
  publicHostname: string | null
  manageCaddyRoute: boolean
  caddyRouteActive: boolean
  caddyRouteError: string | null
  effectiveHost: string
  accessMode: string
  username: string
  retentionKeepCount: number
  autoGcEnabled: boolean
  gcIntervalHours: number
  diskUsageBytes: number | null
  repositoryCount: number | null
  imageCount: number | null
  lastGcAt: number | null
  lastGcStatus: string | null
  lastGcSummary: string | null
  lastGcManifestsDeleted: number | null
  lastGcReclaimedBytes: number | null
  agents: InternalRegistryAgentAccess[]
}

export interface UpdateInternalRegistryInput {
  enabled?: boolean
  localPort?: number
  publicHostname?: string | null
  clearPublicHostname?: boolean
  manageCaddyRoute?: boolean
  retentionKeepCount?: number
  autoGcEnabled?: boolean
  gcIntervalHours?: number
}

export interface InternalRegistryGcResult {
  succeeded: boolean
  manifestsDeleted: number
  protectedDigests: number
  repositoriesScanned: number
  reclaimedBytes: number | null
  diskUsageBytes: number | null
  summary: string
  completedAt: number
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

function isRegistryCredential(value: unknown): value is RegistryCredential {
  return isObject(value) &&
    typeof value.id === 'string' &&
    typeof value.name === 'string' &&
    typeof value.serverAddress === 'string' &&
    typeof value.username === 'string' &&
    typeof value.createdAt === 'number' &&
    typeof value.updatedAt === 'number' &&
    (value.applicationCount === undefined || typeof value.applicationCount === 'number') &&
    (value.verified === undefined || value.verified === null || typeof value.verified === 'boolean') &&
    (value.validationMessage === undefined || value.validationMessage === null || typeof value.validationMessage === 'string')
}

export class RegistryRequestError extends Error {
  constructor(readonly status: number, message: string) {
    super(message)
  }
}

async function registryRequest(path: string, init?: RequestInit): Promise<Response> {
  const response = await request('registries' + path, init, 25_000)
  if (response.ok) return response
  if (response.status === 401) {
    throw new RegistryRequestError(401, 'Your session expired. Sign in again and retry.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  throw new RegistryRequestError(response.status, detail || 'UnHost could not complete this registry request. Try again.')
}

function jsonBody(method: 'POST' | 'PUT', body: object): RequestInit {
  return {
    method,
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  }
}

export async function listRegistries(signal?: AbortSignal): Promise<RegistryCredential[]> {
  const response = await registryRequest('', { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isRegistryCredential)) {
    throw new Error('UnHost returned an unexpected registries response.')
  }
  return value
}

export async function createRegistry(input: CreateRegistryCredentialInput): Promise<RegistryCredential> {
  const response = await registryRequest('', jsonBody('POST', input))
  const value: unknown = await response.json()
  if (!isRegistryCredential(value)) {
    throw new Error('UnHost returned an unexpected registry credential response.')
  }
  return value
}

export async function updateRegistry(id: string, input: UpdateRegistryCredentialInput): Promise<RegistryCredential> {
  const response = await registryRequest('/' + encodeURIComponent(id), jsonBody('PUT', input))
  const value: unknown = await response.json()
  if (!isRegistryCredential(value)) {
    throw new Error('UnHost returned an unexpected registry credential response.')
  }
  return value
}

export async function validateRegistry(id: string): Promise<RegistryValidationResult> {
  const response = await registryRequest('/' + encodeURIComponent(id) + '/validate', { method: 'POST' })
  const value: unknown = await response.json()
  if (!isObject(value) || typeof value.valid !== 'boolean' || typeof value.message !== 'string') {
    throw new Error('UnHost returned an unexpected registry validation response.')
  }
  return {
    valid: value.valid,
    message: value.message,
    verified: typeof value.verified === 'boolean' ? value.verified : true,
  }
}

export async function deleteRegistry(id: string): Promise<void> {
  await registryRequest('/' + encodeURIComponent(id), { method: 'DELETE' })
}

function isInternalRegistryAgentAccess(value: unknown): value is InternalRegistryAgentAccess {
  return isObject(value) &&
    typeof value.clusterId === 'string' &&
    (value.label === null || typeof value.label === 'string') &&
    typeof value.hostname === 'string' &&
    typeof value.connected === 'boolean' &&
    typeof value.registryProxyEnabled === 'boolean' &&
    (value.registryProxyPort === null || typeof value.registryProxyPort === 'number') &&
    typeof value.accessible === 'boolean' &&
    typeof value.accessMode === 'string' &&
    (value.note === null || typeof value.note === 'string')
}

function isInternalRegistryStatus(value: unknown): value is InternalRegistryStatus {
  return isObject(value) &&
    typeof value.enabled === 'boolean' &&
    typeof value.provisioned === 'boolean' &&
    typeof value.running === 'boolean' &&
    typeof value.healthy === 'boolean' &&
    typeof value.state === 'string' &&
    (value.error === null || typeof value.error === 'string') &&
    typeof value.localPort === 'number' &&
    (value.publicHostname === null || typeof value.publicHostname === 'string') &&
    typeof value.manageCaddyRoute === 'boolean' &&
    typeof value.caddyRouteActive === 'boolean' &&
    (value.caddyRouteError === null || typeof value.caddyRouteError === 'string') &&
    typeof value.effectiveHost === 'string' &&
    typeof value.accessMode === 'string' &&
    typeof value.username === 'string' &&
    typeof value.retentionKeepCount === 'number' &&
    typeof value.autoGcEnabled === 'boolean' &&
    typeof value.gcIntervalHours === 'number' &&
    Array.isArray(value.agents) &&
    value.agents.every(isInternalRegistryAgentAccess)
}

function isInternalRegistryGcResult(value: unknown): value is InternalRegistryGcResult {
  return isObject(value) &&
    typeof value.succeeded === 'boolean' &&
    typeof value.manifestsDeleted === 'number' &&
    typeof value.protectedDigests === 'number' &&
    typeof value.repositoriesScanned === 'number' &&
    typeof value.summary === 'string' &&
    typeof value.completedAt === 'number'
}

export async function getInternalRegistry(signal?: AbortSignal): Promise<InternalRegistryStatus> {
  const response = await registryRequest('/internal', { signal })
  const value: unknown = await response.json()
  if (!isInternalRegistryStatus(value)) {
    throw new Error('UnHost returned an unexpected internal registry status response.')
  }
  return value
}

export async function updateInternalRegistry(input: UpdateInternalRegistryInput): Promise<InternalRegistryStatus> {
  const response = await request('registries/internal', jsonBody('PUT', input), 60_000)
  if (!response.ok) {
    if (response.status === 401) throw new RegistryRequestError(401, 'Your session expired. Sign in again and retry.')
    const problem: unknown = await response.json().catch(() => null)
    const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
    throw new RegistryRequestError(response.status, detail || 'UnHost could not update the internal registry settings.')
  }
  const value: unknown = await response.json()
  if (!isInternalRegistryStatus(value)) {
    throw new Error('UnHost returned an unexpected internal registry status response.')
  }
  return value
}

export async function provisionInternalRegistry(): Promise<InternalRegistryStatus> {
  const response = await request('registries/internal/provision', { method: 'POST' }, 90_000)
  if (!response.ok) {
    if (response.status === 401) throw new RegistryRequestError(401, 'Your session expired. Sign in again and retry.')
    const problem: unknown = await response.json().catch(() => null)
    const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
    throw new RegistryRequestError(response.status, detail || 'UnHost could not provision the internal registry.')
  }
  const value: unknown = await response.json()
  if (!isInternalRegistryStatus(value)) {
    throw new Error('UnHost returned an unexpected internal registry status response.')
  }
  return value
}

export async function runInternalRegistryGc(): Promise<InternalRegistryGcResult> {
  const response = await request('registries/internal/gc', { method: 'POST' }, 120_000)
  if (!response.ok) {
    if (response.status === 401) throw new RegistryRequestError(401, 'Your session expired. Sign in again and retry.')
    const problem: unknown = await response.json().catch(() => null)
    const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
    throw new RegistryRequestError(response.status, detail || 'UnHost could not complete internal registry garbage collection.')
  }
  const value: unknown = await response.json()
  if (!isInternalRegistryGcResult(value)) {
    throw new Error('UnHost returned an unexpected internal registry garbage collection response.')
  }
  return value
}

export async function rotateInternalRegistryCredentials(): Promise<InternalRegistryStatus> {
  const response = await request('registries/internal/rotate-credentials', { method: 'POST' }, 60_000)
  if (!response.ok) {
    if (response.status === 401) throw new RegistryRequestError(401, 'Your session expired. Sign in again and retry.')
    const problem: unknown = await response.json().catch(() => null)
    const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
    throw new RegistryRequestError(response.status, detail || 'UnHost could not rotate internal registry credentials.')
  }
  const value: unknown = await response.json()
  if (!isInternalRegistryStatus(value)) {
    throw new Error('UnHost returned an unexpected internal registry status response.')
  }
  return value
}
