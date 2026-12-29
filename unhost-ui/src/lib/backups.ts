import { request } from './auth'

export interface S3ConnectionInput {
  bucket: string
  region: string
  endpointUrl?: string | null
  prefix?: string | null
  accessKeyId: string
  secretAccessKey: string
  forcePathStyle: boolean
}

export interface BackupLocation {
  id: string
  name: string
  bucket: string
  region: string
  endpointUrl: string | null
  prefix: string | null
  accessKeyId: string
  forcePathStyle: boolean
  createdAt: number
  updatedAt: number
  lastBackupAt: number | null
  lastBackupKey: string | null
  validationMessage?: string | null
}

export interface CreateBackupLocationInput extends S3ConnectionInput {
  name: string
}

export interface UpdateBackupLocationInput {
  name: string
  bucket: string
  region: string
  endpointUrl?: string | null
  prefix?: string | null
  accessKeyId: string
  secretAccessKey?: string
  forcePathStyle: boolean
}

export interface S3ConnectionTestResult {
  valid: boolean
  message: string
}

export interface BackupSnapshot {
  key: string
  fileName: string
  sizeBytes: number
  lastModifiedUtc: string
}

export interface ExportBackupResult {
  locationId: string
  locationName: string
  objectKey: string
  fileName: string
  sizeBytes: number
  createdAtUtc: string
}

export interface RestoreBackupResult {
  status: string
  message: string
  restartRequired: boolean
  objectKey: string
  backupCreatedAtUtc: string
}

export interface ListRestoreSnapshotsInput extends S3ConnectionInput {
  bootstrapSecret: string
}

export interface RestoreFromS3Input extends S3ConnectionInput {
  bootstrapSecret: string
  objectKey: string
  passphrase: string
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

function isBackupLocation(value: unknown): value is BackupLocation {
  return isObject(value) &&
    typeof value.id === 'string' &&
    typeof value.name === 'string' &&
    typeof value.bucket === 'string' &&
    typeof value.region === 'string' &&
    (value.endpointUrl === null || value.endpointUrl === undefined || typeof value.endpointUrl === 'string') &&
    (value.prefix === null || value.prefix === undefined || typeof value.prefix === 'string') &&
    typeof value.accessKeyId === 'string' &&
    typeof value.forcePathStyle === 'boolean' &&
    typeof value.createdAt === 'number' &&
    typeof value.updatedAt === 'number' &&
    (value.lastBackupAt === null || value.lastBackupAt === undefined || typeof value.lastBackupAt === 'number') &&
    (value.lastBackupKey === null || value.lastBackupKey === undefined || typeof value.lastBackupKey === 'string') &&
    (value.validationMessage === null || value.validationMessage === undefined || typeof value.validationMessage === 'string')
}

function isBackupSnapshot(value: unknown): value is BackupSnapshot {
  return isObject(value) &&
    typeof value.key === 'string' &&
    typeof value.fileName === 'string' &&
    typeof value.sizeBytes === 'number' &&
    typeof value.lastModifiedUtc === 'string'
}

function isExportBackupResult(value: unknown): value is ExportBackupResult {
  return isObject(value) &&
    typeof value.locationId === 'string' &&
    typeof value.locationName === 'string' &&
    typeof value.objectKey === 'string' &&
    typeof value.fileName === 'string' &&
    typeof value.sizeBytes === 'number' &&
    typeof value.createdAtUtc === 'string'
}

function isRestoreBackupResult(value: unknown): value is RestoreBackupResult {
  return isObject(value) &&
    typeof value.status === 'string' &&
    typeof value.message === 'string' &&
    typeof value.restartRequired === 'boolean' &&
    typeof value.objectKey === 'string' &&
    typeof value.backupCreatedAtUtc === 'string'
}

export class BackupRequestError extends Error {
  constructor(readonly status: number, message: string) {
    super(message)
  }
}

async function backupRequest(path: string, init?: RequestInit, timeoutMs = 45_000): Promise<Response> {
  const response = await request('backups' + path, init, timeoutMs)
  if (response.ok) return response
  if (response.status === 401) {
    throw new BackupRequestError(401, 'Your session expired. Sign in again and retry.')
  }
  if (response.status === 403 && path.startsWith('/restore')) {
    throw new BackupRequestError(403, 'Check your setup key, or reload if setup has already been completed.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  throw new BackupRequestError(response.status, detail || 'UnHost could not complete this backup request. Try again.')
}

function jsonBody(method: 'POST' | 'PUT', body: object): RequestInit {
  return {
    method,
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  }
}

export async function testS3Connection(input: S3ConnectionInput): Promise<S3ConnectionTestResult> {
  const response = await backupRequest('/s3/test', jsonBody('POST', input))
  const value: unknown = await response.json()
  if (!isObject(value) || typeof value.valid !== 'boolean' || typeof value.message !== 'string') {
    throw new Error('UnHost returned an unexpected S3 connection test response.')
  }
  return { valid: value.valid, message: value.message }
}

export async function listBackupLocations(signal?: AbortSignal): Promise<BackupLocation[]> {
  const response = await backupRequest('/locations', { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isBackupLocation)) {
    throw new Error('UnHost returned an unexpected backup locations response.')
  }
  return value
}

export async function createBackupLocation(input: CreateBackupLocationInput): Promise<BackupLocation> {
  const response = await backupRequest('/locations', jsonBody('POST', input))
  const value: unknown = await response.json()
  if (!isBackupLocation(value)) {
    throw new Error('UnHost returned an unexpected backup location response.')
  }
  return value
}

export async function updateBackupLocation(id: string, input: UpdateBackupLocationInput): Promise<BackupLocation> {
  const response = await backupRequest('/locations/' + encodeURIComponent(id), jsonBody('PUT', input))
  const value: unknown = await response.json()
  if (!isBackupLocation(value)) {
    throw new Error('UnHost returned an unexpected backup location response.')
  }
  return value
}

export async function testSavedBackupLocation(
  id: string,
  prefixOverride?: string,
): Promise<S3ConnectionTestResult> {
  const query =
    prefixOverride !== undefined ? `?prefix=${encodeURIComponent(prefixOverride)}` : ''
  const response = await backupRequest('/locations/' + encodeURIComponent(id) + '/test' + query, {
    method: 'POST',
  })
  const value: unknown = await response.json()
  if (!isObject(value) || typeof value.valid !== 'boolean' || typeof value.message !== 'string') {
    throw new Error('UnHost returned an unexpected S3 connection test response.')
  }
  return { valid: value.valid, message: value.message }
}

export async function deleteBackupLocation(id: string): Promise<void> {
  await backupRequest('/locations/' + encodeURIComponent(id), { method: 'DELETE' })
}

export async function listLocationSnapshots(id: string): Promise<BackupSnapshot[]> {
  const response = await backupRequest('/locations/' + encodeURIComponent(id) + '/snapshots')
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isBackupSnapshot)) {
    throw new Error('UnHost returned an unexpected backup snapshots response.')
  }
  return value
}

export async function exportBackupToLocation(id: string, passphrase: string): Promise<ExportBackupResult> {
  const response = await backupRequest(
    '/locations/' + encodeURIComponent(id) + '/export',
    jsonBody('POST', { passphrase }),
    120_000,
  )
  const value: unknown = await response.json()
  if (!isExportBackupResult(value)) {
    throw new Error('UnHost returned an unexpected backup export response.')
  }
  return value
}

export async function restoreFromSavedLocation(
  id: string,
  objectKey: string,
  passphrase: string,
): Promise<RestoreBackupResult> {
  const response = await backupRequest(
    '/locations/' + encodeURIComponent(id) + '/restore',
    jsonBody('POST', { objectKey, passphrase }),
    120_000,
  )
  const value: unknown = await response.json()
  if (!isRestoreBackupResult(value)) {
    throw new Error('UnHost returned an unexpected restore response.')
  }
  return value
}

export async function listRestoreSnapshots(input: ListRestoreSnapshotsInput): Promise<BackupSnapshot[]> {
  const response = await backupRequest('/restore/snapshots', jsonBody('POST', input))
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isBackupSnapshot)) {
    throw new Error('UnHost returned an unexpected restore snapshots response.')
  }
  return value
}

export async function restoreFromS3(input: RestoreFromS3Input): Promise<RestoreBackupResult> {
  const response = await backupRequest('/restore', jsonBody('POST', input), 120_000)
  const value: unknown = await response.json()
  if (!isRestoreBackupResult(value)) {
    throw new Error('UnHost returned an unexpected restore response.')
  }
  return value
}

export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`
  return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`
}
