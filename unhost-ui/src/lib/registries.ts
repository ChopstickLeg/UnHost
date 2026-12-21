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
