import { request } from './auth'

export type ApiKeyScope = 'read' | 'write'
export type ApiKeyStatus = 'active' | 'revoked' | 'expired'

export interface OperatorApiKey {
  id: string
  name: string
  keyPrefix: string
  scope: ApiKeyScope
  status: ApiKeyStatus
  createdAt: string
  expiresAt: string | null
  revokedAt: string | null
  lastUsedAt: string | null
}

export interface CreateOperatorApiKeyInput {
  name: string
  scope: ApiKeyScope
  expiresInDays?: number | null
}

export interface CreateOperatorApiKeyResult {
  key: OperatorApiKey
  token: string
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

function isNullableString(value: unknown): value is string | null {
  return value === null || typeof value === 'string'
}

function isOperatorApiKey(value: unknown): value is OperatorApiKey {
  return isObject(value) &&
    typeof value.id === 'string' &&
    typeof value.name === 'string' &&
    typeof value.keyPrefix === 'string' &&
    (value.scope === 'read' || value.scope === 'write') &&
    (value.status === 'active' || value.status === 'revoked' || value.status === 'expired') &&
    typeof value.createdAt === 'string' &&
    isNullableString(value.expiresAt) &&
    isNullableString(value.revokedAt) &&
    isNullableString(value.lastUsedAt)
}

export class ApiKeyRequestError extends Error {
  constructor(readonly status: number, message: string) {
    super(message)
  }
}

async function apiKeyRequest(path: string, init?: RequestInit): Promise<Response> {
  const response = await request('api-keys' + path, init, 15_000)
  if (response.ok) return response
  if (response.status === 401) {
    throw new ApiKeyRequestError(401, 'Your session expired. Sign in again and retry.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  throw new ApiKeyRequestError(response.status, detail || 'UnHost could not complete this API key request. Try again.')
}

export async function listApiKeys(signal?: AbortSignal): Promise<OperatorApiKey[]> {
  const response = await apiKeyRequest('', { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isOperatorApiKey)) {
    throw new Error('UnHost returned an unexpected API keys response.')
  }
  return value
}

export async function createApiKey(input: CreateOperatorApiKeyInput): Promise<CreateOperatorApiKeyResult> {
  const response = await apiKeyRequest('', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(input),
  })
  const value: unknown = await response.json()
  if (!isObject(value) || !isOperatorApiKey(value.key) || typeof value.token !== 'string') {
    throw new Error('UnHost returned an unexpected API key creation response.')
  }
  return { key: value.key, token: value.token }
}

export async function revokeApiKey(id: string): Promise<OperatorApiKey> {
  const response = await apiKeyRequest('/' + encodeURIComponent(id) + '/revoke', { method: 'POST' })
  const value: unknown = await response.json()
  if (!isOperatorApiKey(value)) {
    throw new Error('UnHost returned an unexpected API key response.')
  }
  return value
}

export async function deleteApiKey(id: string): Promise<void> {
  await apiKeyRequest('/' + encodeURIComponent(id), { method: 'DELETE' })
}
