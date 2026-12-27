import { request } from './auth'
import { isApplicationDeployment, type ApplicationDeployment } from './deployments'
import { isApplicationGitSource, type ApplicationGitSource } from './gitBuilds'
import { isApplicationStorage, type ApplicationStorage, type VolumeMountInput } from './volumes'
import { swarmRequest, type SwarmTarget } from '@/lib/target'

export type ApplicationKind = 'web' | 'worker'
export type ServiceMode = 'replicated' | 'global' | 'replicated-job' | 'global-job' | 'unknown'

interface TaskError {
  taskId: string
  state: string | null
  message: string | null
  error: string | null
}

export interface ServiceTask {
  taskId: string
  slot: number | null
  nodeId: string | null
  nodeHostname: string | null
  desiredState: string | null
  state: string | null
  message: string | null
  error: string | null
  image: string | null
  createdAt: string | null
  updatedAt: string | null
}

export type EnvironmentVariableStatus = 'active' | 'changing' | 'adding' | 'mixed' | 'waiting' | 'unknown'

export interface EnvironmentVariable {
  name: string
  value: string
  activeStatus?: EnvironmentVariableStatus | null
  runningValues?: string[] | null
}

export interface InitialSecret {
  name: string
  value: string
  target?: string
}

export interface ApplicationSecret {
  name: string
  target: string
  mountPath: string
  version: number
  updatedAt: number | null
  secretId: string
  activeOnRunningTasks: boolean
  activeVersion: number | null
  managed?: boolean
}

export interface ApplicationSettings {
  environmentVariables: EnvironmentVariable[]
  secrets: ApplicationSecret[]
  activeEnvironmentVariables: EnvironmentVariable[] | null
  activeSecrets: ApplicationSecret[] | null
  inSync: boolean
  runningTaskCount: number
  runningTasksConsistent: boolean
  taskSpecsComplete?: boolean
}

export interface Application {
  id: string
  name: string
  managed: boolean
  kind: ApplicationKind | null
  image: string | null
  version?: number | null
  digest: string | null
  desiredReplicas: number | null
  runningReplicas: number | null
  rolloutStatus: string | null
  rolloutMessage: string | null
  taskErrors: TaskError[] | null
  registryCredentialId?: string | null
  settings?: ApplicationSettings | null
  gitSource?: ApplicationGitSource | null
  latestDeployment?: ApplicationDeployment | null
  lastWorkingDeployment?: ApplicationDeployment | null
  storage?: ApplicationStorage | null
  serviceMode?: ServiceMode | null
  canScale?: boolean
  canRestart?: boolean
  stackName?: string | null
  logDriver?: string | null
  completedTasks?: number | null
  tasks?: ServiceTask[] | null
}

interface Deployment {
  name: string
  kind: ApplicationKind
  image: string
  replicas: number
  registryCredentialId?: string | null
  environmentVariables?: EnvironmentVariable[]
  secrets?: InitialSecret[]
  storageNodeId?: string | null
  volumes?: VolumeMountInput[]
}

export type LogEvent =
  | { kind: 'ready' }
  | { kind: 'warning'; text: string }
  | { kind: 'log'; stream: 'stdout' | 'stderr' | 'combined'; text: string }

export const maximumLogTail = 1000

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

function isNullableString(value: unknown): value is string | null {
  return typeof value === 'string' || value === null
}

function isNullableNumber(value: unknown): value is number | null {
  return typeof value === 'number' || value === null
}

function isReplicaCount(value: unknown): value is number | null {
  return typeof value === 'number' || value === null
}

function isTaskError(value: unknown): value is TaskError {
  return isObject(value) && typeof value.taskId === 'string' && isNullableString(value.state) &&
    isNullableString(value.message) && isNullableString(value.error)
}

function isServiceMode(value: unknown): value is ServiceMode {
  return value === 'replicated' || value === 'global' ||
    value === 'replicated-job' || value === 'global-job' || value === 'unknown'
}

function isServiceTask(value: unknown): value is ServiceTask {
  return isObject(value) &&
    typeof value.taskId === 'string' &&
    isNullableNumber(value.slot) &&
    isNullableString(value.nodeId) &&
    isNullableString(value.nodeHostname) &&
    isNullableString(value.desiredState) &&
    isNullableString(value.state) &&
    isNullableString(value.message) &&
    isNullableString(value.error) &&
    isNullableString(value.image) &&
    isNullableString(value.createdAt) &&
    isNullableString(value.updatedAt)
}

function isEnvironmentVariableStatus(value: unknown): value is EnvironmentVariableStatus {
  return value === 'active' || value === 'changing' || value === 'adding' ||
    value === 'mixed' || value === 'waiting' || value === 'unknown'
}

function isEnvironmentVariable(value: unknown): value is EnvironmentVariable {
  return isObject(value) && typeof value.name === 'string' && typeof value.value === 'string' &&
    (value.activeStatus === undefined || value.activeStatus === null || isEnvironmentVariableStatus(value.activeStatus)) &&
    (value.runningValues === undefined || value.runningValues === null ||
      (Array.isArray(value.runningValues) && value.runningValues.every(item => typeof item === 'string')))
}

function isApplicationSecret(value: unknown): value is ApplicationSecret {
  return isObject(value) &&
    typeof value.name === 'string' &&
    typeof value.target === 'string' &&
    typeof value.mountPath === 'string' &&
    typeof value.version === 'number' &&
    isNullableNumber(value.updatedAt) &&
    typeof value.secretId === 'string' &&
    typeof value.activeOnRunningTasks === 'boolean' &&
    (value.activeVersion === undefined || isNullableNumber(value.activeVersion)) &&
    (value.managed === undefined || typeof value.managed === 'boolean')
}

function isApplicationSettings(value: unknown): value is ApplicationSettings {
  return isObject(value) &&
    Array.isArray(value.environmentVariables) && value.environmentVariables.every(isEnvironmentVariable) &&
    Array.isArray(value.secrets) && value.secrets.every(isApplicationSecret) &&
    (value.activeEnvironmentVariables === null ||
      (Array.isArray(value.activeEnvironmentVariables) && value.activeEnvironmentVariables.every(isEnvironmentVariable))) &&
    (value.activeSecrets === null ||
      (Array.isArray(value.activeSecrets) && value.activeSecrets.every(isApplicationSecret))) &&
    typeof value.inSync === 'boolean' &&
    typeof value.runningTaskCount === 'number' &&
    typeof value.runningTasksConsistent === 'boolean' &&
    (value.taskSpecsComplete === undefined || typeof value.taskSpecsComplete === 'boolean')
}

function isApplication(value: unknown): value is Application {
  return isObject(value) && typeof value.id === 'string' && typeof value.name === 'string' &&
    typeof value.managed === 'boolean' && (value.kind === 'web' || value.kind === 'worker' || value.kind === null) &&
    isNullableString(value.image) && isNullableString(value.digest) &&
    (value.version === undefined || value.version === null || typeof value.version === 'number') &&
    (value.registryCredentialId === undefined || isNullableString(value.registryCredentialId)) &&
    (value.settings === undefined || value.settings === null || isApplicationSettings(value.settings)) &&
    (value.gitSource === undefined || value.gitSource === null || isApplicationGitSource(value.gitSource)) &&
    (value.latestDeployment === undefined || value.latestDeployment === null || isApplicationDeployment(value.latestDeployment)) &&
    (value.lastWorkingDeployment === undefined || value.lastWorkingDeployment === null || isApplicationDeployment(value.lastWorkingDeployment)) &&
    (value.storage === undefined || value.storage === null || isApplicationStorage(value.storage)) &&
    (value.serviceMode === undefined || value.serviceMode === null || isServiceMode(value.serviceMode)) &&
    (value.canScale === undefined || typeof value.canScale === 'boolean') &&
    (value.canRestart === undefined || typeof value.canRestart === 'boolean') &&
    (value.stackName === undefined || isNullableString(value.stackName)) &&
    (value.logDriver === undefined || isNullableString(value.logDriver)) &&
    (value.completedTasks === undefined || isNullableNumber(value.completedTasks)) &&
    (value.tasks === undefined || value.tasks === null || (Array.isArray(value.tasks) && value.tasks.every(isServiceTask))) &&
    isReplicaCount(value.desiredReplicas) && isReplicaCount(value.runningReplicas) &&
    isNullableString(value.rolloutStatus) && isNullableString(value.rolloutMessage) &&
    (value.taskErrors === null || (Array.isArray(value.taskErrors) && value.taskErrors.every(isTaskError)))
}

export class ApplicationRequestError extends Error {
  constructor(readonly status: number, message: string) {
    super(message)
  }
}

async function applicationRequest(
  path: string, target: SwarmTarget, init?: RequestInit, tail?: number,
  extraQuery?: Record<string, string>,
): Promise<Response> {
  const { prefix, swarmId } = swarmRequest(target)
  const query = new URLSearchParams({ swarmId })
  if (tail !== undefined) query.set('tail', String(tail))
  if (extraQuery) {
    for (const [key, value] of Object.entries(extraQuery)) {
      query.set(key, value)
    }
  }
  const response = await request(prefix + 'docker/' + path + '?' + query, init, tail === undefined ? 60_000 : null)
  if (response.ok) return response
  if (response.status === 401) {
    throw new ApplicationRequestError(401, 'Your session expired. Sign in again and retry.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  const fallback = response.status === 501 && tail !== undefined
    ? 'The configured logging driver does not support live logs.'
    : 'UnHost could not complete this request. Try again.'
  throw new ApplicationRequestError(response.status, detail || fallback)
}

function servicePath(id: string) {
  return 'service/' + encodeURIComponent(id)
}

function jsonRequest(method: 'POST' | 'PUT', body: object): RequestInit {
  return { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }
}

function postJson(body: object): RequestInit {
  return jsonRequest('POST', body)
}

export async function listApplications(swarmId: SwarmTarget, signal?: AbortSignal): Promise<Application[]> {
  const response = await applicationRequest('services', swarmId, { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isApplication)) {
    throw new Error('UnHost returned an unexpected applications response.')
  }
  return value
}

export async function inspectApplication(swarmId: SwarmTarget, id: string, signal?: AbortSignal): Promise<Application> {
  const response = await applicationRequest(servicePath(id), swarmId, { signal })
  const value: unknown = await response.json()
  if (!isApplication(value)) {
    throw new Error('UnHost returned an unexpected application response.')
  }
  return value
}

export async function deployApplication(swarmId: SwarmTarget, deployment: Deployment): Promise<string> {
  const { name, kind, image, replicas, registryCredentialId, environmentVariables, secrets, storageNodeId, volumes } = deployment
  const body: Record<string, unknown> = {
    name, kind, image, mode: { replicated: { replicas } },
  }
  if (registryCredentialId) {
    body.registryCredentialId = registryCredentialId
  }
  if (environmentVariables && environmentVariables.length > 0) {
    body.environmentVariables = environmentVariables
  }
  if (secrets && secrets.length > 0) {
    body.secrets = secrets.map(secret => ({
      name: secret.name,
      value: secret.value,
      ...(secret.target ? { target: secret.target } : {}),
    }))
  }
  if (volumes && volumes.length > 0) {
    body.storageNodeId = storageNodeId ?? null
    body.volumes = volumes.map(volume => ({
      volumeName: volume.volumeName,
      mountPath: volume.mountPath,
      readOnly: Boolean(volume.readOnly),
    }))
  }
  const response = await applicationRequest('service', swarmId, postJson(body))
  const value: unknown = await response.json()
  if (!isObject(value) || typeof value.id !== 'string' || !value.id) {
    throw new Error('UnHost did not return the deployed application ID. Refresh the applications list.')
  }
  return value.id
}

export async function updateApplicationImage(
  swarmId: SwarmTarget,
  id: string,
  version: number,
  image: string,
  registryCredentialId: string | null,
): Promise<void> {
  const extraQuery: Record<string, string> = {
    version: String(version),
    registryCredentialId: registryCredentialId ?? '',
  }
  await applicationRequest(
    servicePath(id) + '/update',
    swarmId,
    postJson({ taskTemplate: { containerSpec: { image } } }),
    undefined,
    extraQuery,
  )
}

export async function updateApplicationEnvironment(
  swarmId: SwarmTarget,
  id: string,
  version: number,
  variables: EnvironmentVariable[],
): Promise<void> {
  await applicationRequest(
    servicePath(id) + '/env',
    swarmId,
    jsonRequest('PUT', { variables }),
    undefined,
    { version: String(version) },
  )
}

export async function createApplicationSecret(
  swarmId: SwarmTarget,
  id: string,
  version: number,
  secret: InitialSecret,
): Promise<ApplicationSecret> {
  const body: Record<string, unknown> = {
    name: secret.name,
    value: secret.value,
  }
  if (secret.target) {
    body.target = secret.target
  }
  const response = await applicationRequest(
    servicePath(id) + '/secrets',
    swarmId,
    postJson(body),
    undefined,
    { version: String(version) },
  )
  const value: unknown = await response.json()
  if (!isObject(value) || !isApplicationSecret(value.secret)) {
    throw new Error('UnHost returned an unexpected secret response.')
  }
  return value.secret
}

export async function rotateApplicationSecret(
  swarmId: SwarmTarget,
  id: string,
  version: number,
  secretName: string,
  secretValue: string,
): Promise<ApplicationSecret> {
  const response = await applicationRequest(
    servicePath(id) + '/secrets/' + encodeURIComponent(secretName) + '/rotate',
    swarmId,
    postJson({ value: secretValue }),
    undefined,
    { version: String(version) },
  )
  const value: unknown = await response.json()
  if (!isObject(value) || !isApplicationSecret(value.secret)) {
    throw new Error('UnHost returned an unexpected secret response.')
  }
  return value.secret
}

export async function removeApplicationSecret(
  swarmId: SwarmTarget,
  id: string,
  version: number,
  secretName: string,
): Promise<void> {
  await applicationRequest(
    servicePath(id) + '/secrets/' + encodeURIComponent(secretName),
    swarmId,
    { method: 'DELETE' },
    undefined,
    { version: String(version) },
  )
}

export async function scaleApplication(
  swarmId: SwarmTarget, id: string, replicas: number, version?: number | null,
): Promise<void> {
  const extraQuery = version !== undefined && version !== null ? { version: String(version) } : undefined
  await applicationRequest(servicePath(id) + '/scale', swarmId, postJson({ replicas }), undefined, extraQuery)
}

export async function restartApplication(
  swarmId: SwarmTarget, id: string, key: string, version?: number | null,
): Promise<void> {
  const extraQuery = version !== undefined && version !== null ? { version: String(version) } : undefined
  await applicationRequest(servicePath(id) + '/restart', swarmId, {
    method: 'POST', headers: { 'Idempotency-Key': key },
  }, undefined, extraQuery)
}

export async function removeApplication(swarmId: SwarmTarget, id: string): Promise<void> {
  await applicationRequest(servicePath(id), swarmId, { method: 'DELETE' })
}

export async function followApplicationLogs(
  options: { swarmId: SwarmTarget; id: string; tail: number; signal: AbortSignal },
  onEvent: (event: LogEvent) => void,
): Promise<void> {
  const { id, swarmId, tail, signal } = options
  const response = await applicationRequest(servicePath(id) + '/logs', swarmId, {
    headers: { Accept: 'text/event-stream' }, signal,
  }, tail)
  if (!response.body || !response.headers.get('Content-Type')?.includes('text/event-stream')) {
    throw new Error('UnHost did not return a log stream.')
  }

  const reader = response.body.getReader()
  const decoder = new TextDecoder()
  let line = ''
  let previousCR = false
  let event = ''
  let data: string[] = []
  function readLine() {
    if (!line) {
      if (event === 'ready') onEvent({ kind: 'ready' })
      if (event === 'error' && data.length) {
        const entry: unknown = JSON.parse(data.join('\n'))
        const detail = isObject(entry) && typeof entry.text === 'string' && entry.text.trim()
          ? entry.text.trim()
          : 'Docker reported an error while reading service logs.'
        onEvent({ kind: 'warning', text: detail })
      }
      if (event === 'log' && data.length) {
        const entry: unknown = JSON.parse(data.join('\n'))
        if (!isObject(entry) || typeof entry.text !== 'string' ||
          (entry.stream !== 'stderr' && entry.stream !== 'stdout' && entry.stream !== 'combined')) {
          throw new Error('UnHost returned an invalid log entry.')
        }
        onEvent({ kind: 'log', stream: entry.stream, text: entry.text })
      }
      event = ''
      data = []
    } else if (line.startsWith('event:')) {
      event = line.slice(6).replace(/^ /, '')
    } else if (line.startsWith('data:')) {
      data.push(line.slice(5).replace(/^ /, ''))
    }
    line = ''
  }

  try {
    while (!signal.aborted) {
      const { done, value } = await reader.read()
      if (done || signal.aborted) break
      for (const char of decoder.decode(value, { stream: true })) {
        if (char === '\r' || (char === '\n' && !previousCR)) readLine()
        else if (char !== '\n') line += char
        previousCR = char === '\r'
      }
    }
  } finally {
    await reader.cancel().catch(() => undefined)
    reader.releaseLock()
  }
}
