import { request } from './auth'
import { swarmRequest, type SwarmTarget } from '@/lib/target'

export interface VolumeMountInput {
  volumeName: string
  mountPath: string
  readOnly?: boolean
}

export interface ApplicationVolumeMount {
  volumeName: string
  mountPath: string
  readOnly: boolean
}

export interface ApplicationStorage {
  volumes: ApplicationVolumeMount[]
  storageNodeId: string | null
  storageNodeHostname: string | null
  storageNodeStatus: string | null
  storageNodeAvailability: string | null
  storageNodeReadiness: string | null
  waitingReason: string | null
  singleWriterEnforced: boolean
  updateOrder: string | null
}

export interface SwarmVolume {
  name: string
  storageNodeId: string | null
  storageNodeHostname: string | null
  storageNodeStatus: string | null
  attachedApplicationName: string | null
  attachedServiceId: string | null
  mountPath: string | null
  lastApplicationName: string | null
  existsOnConnectedManager: boolean
  canDeleteViaApi: boolean
  deleteHint: string | null
  createdAt: number | null
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

function isNullableString(value: unknown): value is string | null {
  return typeof value === 'string' || value === null
}

function isNullableNumber(value: unknown): value is number | null {
  return typeof value === 'number' || value === null
}

export function isApplicationVolumeMount(value: unknown): value is ApplicationVolumeMount {
  return isObject(value) &&
    typeof value.volumeName === 'string' &&
    typeof value.mountPath === 'string' &&
    typeof value.readOnly === 'boolean'
}

export function isApplicationStorage(value: unknown): value is ApplicationStorage {
  return isObject(value) &&
    Array.isArray(value.volumes) && value.volumes.every(isApplicationVolumeMount) &&
    isNullableString(value.storageNodeId) &&
    isNullableString(value.storageNodeHostname) &&
    isNullableString(value.storageNodeStatus) &&
    isNullableString(value.storageNodeAvailability) &&
    isNullableString(value.storageNodeReadiness) &&
    isNullableString(value.waitingReason) &&
    typeof value.singleWriterEnforced === 'boolean' &&
    isNullableString(value.updateOrder)
}

export function isSwarmVolume(value: unknown): value is SwarmVolume {
  return isObject(value) &&
    typeof value.name === 'string' &&
    isNullableString(value.storageNodeId) &&
    isNullableString(value.storageNodeHostname) &&
    isNullableString(value.storageNodeStatus) &&
    isNullableString(value.attachedApplicationName) &&
    isNullableString(value.attachedServiceId) &&
    isNullableString(value.mountPath) &&
    isNullableString(value.lastApplicationName) &&
    typeof value.existsOnConnectedManager === 'boolean' &&
    typeof value.canDeleteViaApi === 'boolean' &&
    isNullableString(value.deleteHint) &&
    isNullableNumber(value.createdAt)
}

async function volumeRequest(
  path: string,
  target: SwarmTarget,
  init?: RequestInit,
  extraQuery?: Record<string, string>,
): Promise<Response> {
  const { prefix, swarmId } = swarmRequest(target)
  const query = new URLSearchParams({ swarmId })
  if (extraQuery) {
    for (const [key, value] of Object.entries(extraQuery)) {
      query.set(key, value)
    }
  }
  const response = await request(prefix + 'docker/' + path + '?' + query, init, 60_000)
  if (response.ok) return response
  if (response.status === 401) {
    throw new Error('Your session expired. Sign in again and retry.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  throw new Error(detail || 'UnHost could not complete this volume request. Try again.')
}

export async function listSwarmVolumes(target: SwarmTarget, signal?: AbortSignal): Promise<SwarmVolume[]> {
  const response = await volumeRequest('volumes', target, { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isSwarmVolume)) {
    throw new Error('UnHost returned an unexpected volumes response.')
  }
  return value
}

export async function createSwarmVolume(
  target: SwarmTarget,
  name: string,
  storageNodeId: string,
): Promise<SwarmVolume> {
  const response = await volumeRequest('volumes', target, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ name, storageNodeId }),
  })
  const value: unknown = await response.json()
  if (!isSwarmVolume(value)) {
    throw new Error('UnHost returned an unexpected volume response.')
  }
  return value
}

export async function removeSwarmVolume(
  target: SwarmTarget,
  name: string,
  forgetOnly = false,
): Promise<void> {
  await volumeRequest(
    `volumes/${encodeURIComponent(name)}`,
    target,
    { method: 'DELETE' },
    forgetOnly ? { forgetOnly: 'true' } : undefined,
  )
}

export async function updateApplicationVolumes(
  target: SwarmTarget,
  serviceId: string,
  version: number,
  storageNodeId: string | null,
  volumes: VolumeMountInput[],
): Promise<void> {
  await volumeRequest(
    `service/${encodeURIComponent(serviceId)}/volumes`,
    target,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        storageNodeId: volumes.length > 0 ? storageNodeId : null,
        volumes: volumes.map(v => ({
          volumeName: v.volumeName,
          mountPath: v.mountPath,
          readOnly: Boolean(v.readOnly),
        })),
      }),
    },
    { version: String(version) },
  )
}
