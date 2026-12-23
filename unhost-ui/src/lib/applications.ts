import { request } from './auth'
import { swarmRequest, type SwarmTarget } from '@/lib/target'

export type ApplicationKind = 'web' | 'worker'

interface TaskError {
  taskId: string
  state: string | null
  message: string | null
  error: string | null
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
}

interface Deployment {
  name: string
  kind: ApplicationKind
  image: string
  replicas: number
  registryCredentialId?: string | null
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

function isReplicaCount(value: unknown): value is number | null {
  return typeof value === 'number' || value === null
}

function isTaskError(value: unknown): value is TaskError {
  return isObject(value) && typeof value.taskId === 'string' && isNullableString(value.state) &&
    isNullableString(value.message) && isNullableString(value.error)
}

function isApplication(value: unknown): value is Application {
  return isObject(value) && typeof value.id === 'string' && typeof value.name === 'string' &&
    typeof value.managed === 'boolean' && (value.kind === 'web' || value.kind === 'worker' || value.kind === null) &&
    isNullableString(value.image) && isNullableString(value.digest) &&
    (value.version === undefined || value.version === null || typeof value.version === 'number') &&
    (value.registryCredentialId === undefined || isNullableString(value.registryCredentialId)) &&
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

function postJson(body: object): RequestInit {
  return { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }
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
  const { name, kind, image, replicas, registryCredentialId } = deployment
  const body: Record<string, unknown> = {
    name, kind, image, mode: { replicated: { replicas } },
  }
  if (registryCredentialId) {
    body.registryCredentialId = registryCredentialId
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

export async function scaleApplication(swarmId: SwarmTarget, id: string, replicas: number): Promise<void> {
  await applicationRequest(servicePath(id) + '/scale', swarmId, postJson({ replicas }))
}

export async function restartApplication(swarmId: SwarmTarget, id: string, key: string): Promise<void> {
  await applicationRequest(servicePath(id) + '/restart', swarmId, {
    method: 'POST', headers: { 'Idempotency-Key': key },
  })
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
