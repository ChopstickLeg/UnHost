import { request } from './auth'

export interface GitHubAppInstallation {
  installationId: number
  accountLogin: string
  accountType: string
  repositorySelection: string
  htmlUrl: string | null
  suspendedAt: number | null
  syncedAt: number
}

export interface GitHubAppConnection {
  id: string
  gitHubAppId: number
  name: string
  slug: string
  ownerLogin: string
  ownerType: string
  htmlUrl: string
  installUrl: string
  webhookUrl: string
  publicBaseUrl: string
  installations: GitHubAppInstallation[]
  linkedApplicationCount: number
  createdAt: number
  updatedAt: number
}

export interface GitHubAppManifest {
  state: string
  submissionUrl: string
  manifestJson: string
  webhookUrl: string
  expiresAt: number
}

export interface GitHubRepository {
  id: number
  installationId: number
  name: string
  fullName: string
  private: boolean
  htmlUrl: string
  cloneUrl: string
  defaultBranch: string
  archived: boolean
  disabled: boolean
}

export interface GitHubBranch {
  name: string
  commitSha: string
  protected: boolean
}

export interface GitHubDockerfileLocation {
  path: string
  suggestedBuildContext: string
}

export interface GitHubDockerfileList {
  dockerfiles: GitHubDockerfileLocation[]
  truncated: boolean
}

export interface GitHubWebhookDelivery {
  id: string
  deliveryId: string
  eventName: string
  repositoryId: number | null
  repositoryFullName: string | null
  ref: string | null
  branchName: string | null
  commitSha: string | null
  pusher: string | null
  outcome: string
  detail: string | null
  triggeredBuildIds: string[]
  receivedAt: number
}

export interface CreateGitHubAppManifestInput {
  name: string
  organization?: string | null
  publicBaseUrl?: string | null
}

export class GitHubRequestError extends Error {
  constructor(readonly status: number, message: string) {
    super(message)
  }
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

function isGitHubInstallation(value: unknown): value is GitHubAppInstallation {
  return isObject(value) &&
    typeof value.installationId === 'number' &&
    typeof value.accountLogin === 'string' &&
    typeof value.accountType === 'string' &&
    typeof value.repositorySelection === 'string' &&
    isNullableString(value.htmlUrl) &&
    isNullableNumber(value.suspendedAt) &&
    typeof value.syncedAt === 'number'
}

function isGitHubAppConnection(value: unknown): value is GitHubAppConnection {
  return isObject(value) &&
    typeof value.id === 'string' &&
    typeof value.gitHubAppId === 'number' &&
    typeof value.name === 'string' &&
    typeof value.slug === 'string' &&
    typeof value.ownerLogin === 'string' &&
    typeof value.ownerType === 'string' &&
    typeof value.htmlUrl === 'string' &&
    typeof value.installUrl === 'string' &&
    typeof value.webhookUrl === 'string' &&
    typeof value.publicBaseUrl === 'string' &&
    Array.isArray(value.installations) &&
    value.installations.every(isGitHubInstallation) &&
    typeof value.linkedApplicationCount === 'number' &&
    typeof value.createdAt === 'number' &&
    typeof value.updatedAt === 'number'
}

function isGitHubManifest(value: unknown): value is GitHubAppManifest {
  return isObject(value) &&
    typeof value.state === 'string' &&
    typeof value.submissionUrl === 'string' &&
    typeof value.manifestJson === 'string' &&
    typeof value.webhookUrl === 'string' &&
    typeof value.expiresAt === 'number'
}

function isGitHubRepository(value: unknown): value is GitHubRepository {
  return isObject(value) &&
    typeof value.id === 'number' &&
    typeof value.installationId === 'number' &&
    typeof value.name === 'string' &&
    typeof value.fullName === 'string' &&
    typeof value.private === 'boolean' &&
    typeof value.htmlUrl === 'string' &&
    typeof value.cloneUrl === 'string' &&
    typeof value.defaultBranch === 'string' &&
    typeof value.archived === 'boolean' &&
    typeof value.disabled === 'boolean'
}

function isGitHubBranch(value: unknown): value is GitHubBranch {
  return isObject(value) &&
    typeof value.name === 'string' &&
    typeof value.commitSha === 'string' &&
    typeof value.protected === 'boolean'
}

function isGitHubDockerfileLocation(value: unknown): value is GitHubDockerfileLocation {
  return isObject(value) &&
    typeof value.path === 'string' &&
    typeof value.suggestedBuildContext === 'string'
}

function isGitHubDockerfileList(value: unknown): value is GitHubDockerfileList {
  return isObject(value) &&
    Array.isArray(value.dockerfiles) &&
    value.dockerfiles.every(isGitHubDockerfileLocation) &&
    typeof value.truncated === 'boolean'
}

function isGitHubWebhookDelivery(value: unknown): value is GitHubWebhookDelivery {
  return isObject(value) &&
    typeof value.id === 'string' &&
    typeof value.deliveryId === 'string' &&
    typeof value.eventName === 'string' &&
    isNullableNumber(value.repositoryId) &&
    isNullableString(value.repositoryFullName) &&
    isNullableString(value.ref) &&
    isNullableString(value.branchName) &&
    isNullableString(value.commitSha) &&
    isNullableString(value.pusher) &&
    typeof value.outcome === 'string' &&
    isNullableString(value.detail) &&
    Array.isArray(value.triggeredBuildIds) &&
    value.triggeredBuildIds.every(item => typeof item === 'string') &&
    typeof value.receivedAt === 'number'
}

async function githubRequest(path: string, init?: RequestInit): Promise<Response> {
  const response = await request('github' + path, init, 30_000)
  if (response.ok) return response
  if (response.status === 401) {
    throw new GitHubRequestError(401, 'Your session expired. Sign in again and retry.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  throw new GitHubRequestError(response.status, detail || 'UnHost could not complete this GitHub request. Try again.')
}

export async function listGitHubApps(signal?: AbortSignal): Promise<GitHubAppConnection[]> {
  const response = await githubRequest('/apps', { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isGitHubAppConnection)) {
    throw new Error('UnHost returned an unexpected GitHub Apps response.')
  }
  return value
}

export async function createGitHubAppManifest(input: CreateGitHubAppManifestInput): Promise<GitHubAppManifest> {
  const response = await githubRequest('/apps/manifest', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      name: input.name,
      organization: input.organization || null,
      publicBaseUrl: input.publicBaseUrl || null,
    }),
  })
  const value: unknown = await response.json()
  if (!isGitHubManifest(value)) {
    throw new Error('UnHost returned an unexpected GitHub App manifest response.')
  }
  return value
}

export async function syncGitHubAppInstallations(id: string): Promise<GitHubAppConnection> {
  const response = await githubRequest('/apps/' + encodeURIComponent(id) + '/sync', { method: 'POST' })
  const value: unknown = await response.json()
  if (!isGitHubAppConnection(value)) {
    throw new Error('UnHost returned an unexpected GitHub App response.')
  }
  return value
}

export async function deleteGitHubApp(id: string): Promise<void> {
  await githubRequest('/apps/' + encodeURIComponent(id), { method: 'DELETE' })
}

export async function listGitHubRepositories(
  appId: string,
  installationId?: number,
  signal?: AbortSignal,
): Promise<GitHubRepository[]> {
  const query = installationId ? `?installationId=${encodeURIComponent(String(installationId))}` : ''
  const response = await githubRequest('/apps/' + encodeURIComponent(appId) + '/repositories' + query, { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isGitHubRepository)) {
    throw new Error('UnHost returned an unexpected GitHub repositories response.')
  }
  return value
}

export async function listGitHubBranches(
  appId: string,
  installationId: number,
  repositoryFullName: string,
  signal?: AbortSignal,
): Promise<GitHubBranch[]> {
  const query = new URLSearchParams({
    installationId: String(installationId),
    repository: repositoryFullName,
  })
  const response = await githubRequest('/apps/' + encodeURIComponent(appId) + '/branches?' + query, { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isGitHubBranch)) {
    throw new Error('UnHost returned an unexpected GitHub branches response.')
  }
  return value
}

export async function listGitHubDockerfiles(
  appId: string,
  installationId: number,
  repositoryFullName: string,
  gitRef?: string,
  signal?: AbortSignal,
): Promise<GitHubDockerfileList> {
  const query = new URLSearchParams({
    installationId: String(installationId),
    repository: repositoryFullName,
  })
  if (gitRef?.trim()) {
    query.set('gitRef', gitRef.trim())
  }
  const response = await githubRequest('/apps/' + encodeURIComponent(appId) + '/dockerfiles?' + query, { signal })
  const value: unknown = await response.json()
  if (!isGitHubDockerfileList(value)) {
    throw new Error('UnHost returned an unexpected GitHub Dockerfiles response.')
  }
  return value
}

export async function listGitHubWebhookDeliveries(
  appId: string,
  limit = 50,
  signal?: AbortSignal,
): Promise<GitHubWebhookDelivery[]> {
  const response = await githubRequest(
    `/apps/${encodeURIComponent(appId)}/deliveries?limit=${encodeURIComponent(String(limit))}`,
    { signal },
  )
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isGitHubWebhookDelivery)) {
    throw new Error('UnHost returned an unexpected GitHub webhook deliveries response.')
  }
  return value
}

export function submitGitHubManifestForm(submissionUrl: string, manifestJson: string): void {
  const form = document.createElement('form')
  form.method = 'POST'
  form.action = submissionUrl
  form.style.display = 'none'

  const input = document.createElement('input')
  input.type = 'hidden'
  input.name = 'manifest'
  input.value = manifestJson
  form.appendChild(input)

  document.body.appendChild(form)
  form.submit()
}
