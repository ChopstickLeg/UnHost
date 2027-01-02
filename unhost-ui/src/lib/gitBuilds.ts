import { request } from './auth'
import { ApplicationRequestError, type ApplicationKind, type EnvironmentVariable, type InitialSecret } from './applications'
import type { VolumeMountInput } from './volumes'
import { swarmRequest, type SwarmTarget } from './target'

export interface BuilderStatus {
  configured: boolean
  reachable: boolean
  mode: string
  engineVersion: string | null
  error: string | null
}

export interface ApplicationGitSource {
  repositoryUrl: string
  defaultRef: string
  dockerfilePath: string
  buildContext: string
  targetRepository: string
  registryCredentialId: string | null
  hasGitCredentials: boolean
  gitUsername: string | null
  createdAt: number
  updatedAt: number
  gitHubAppId?: string | null
  gitHubInstallationId?: number | null
  gitHubRepositoryId?: number | null
  gitHubRepositoryFullName?: string | null
  autoDeployEnabled?: boolean
  autoDeployBranch?: string | null
  useInternalRegistry?: boolean
  effectiveTargetRepository?: string | null
}

export interface GitBuildSummary {
  id: string
  swarmId: string
  applicationName: string
  repositoryUrl: string
  requestedRef: string
  resolvedCommit: string | null
  dockerfilePath: string
  buildContext: string
  targetRepository: string
  registryCredentialId: string | null
  registryCredentialName: string | null
  status: string
  currentStage: string
  failedStage: string | null
  imageDigest: string | null
  imageReference: string | null
  serviceId: string | null
  errorMessage: string | null
  createdAt: number
  startedAt: number | null
  finishedAt: number | null
  trigger?: string
  webhookDeliveryId?: string | null
  triggerSummary?: string | null
}

export interface GitBuild extends GitBuildSummary {
  logs: string
  logTruncated: boolean
}

export interface GitBuildLogEvent {
  stage: string
  text: string
}

export interface GitBuildStageEvent {
  status: string
  currentStage: string
  resolvedCommit: string | null
  imageDigest: string | null
  imageReference: string | null
  serviceId: string | null
  failedStage: string | null
  errorMessage: string | null
  startedAt: number | null
  finishedAt: number | null
}

export type GitBuildStreamEvent =
  | { kind: 'snapshot'; build: GitBuild }
  | { kind: 'stage'; stage: GitBuildStageEvent }
  | { kind: 'log'; log: GitBuildLogEvent }
  | { kind: 'done'; build: GitBuild }

export interface CreateGitApplicationInput {
  name: string
  kind: ApplicationKind
  replicas: number
  repositoryUrl: string
  gitRef: string
  dockerfilePath?: string
  buildContext?: string
  targetRepository?: string | null
  registryCredentialId?: string | null
  gitUsername?: string | null
  gitToken?: string | null
  environmentVariables?: EnvironmentVariable[]
  secrets?: InitialSecret[]
  storageNodeId?: string | null
  volumes?: VolumeMountInput[]
  gitHubAppId?: string | null
  gitHubInstallationId?: number | null
  gitHubRepositoryId?: number | null
  gitHubRepositoryFullName?: string | null
  autoDeployEnabled?: boolean
  autoDeployBranch?: string | null
  useInternalRegistry?: boolean
  effectiveTargetRepository?: string | null
}

export interface UpsertApplicationGitSourceInput {
  repositoryUrl: string
  defaultRef: string
  dockerfilePath?: string
  buildContext?: string
  targetRepository?: string | null
  registryCredentialId?: string | null
  gitUsername?: string | null
  gitToken?: string | null
  clearGitCredentials?: boolean
  gitHubAppId?: string | null
  gitHubInstallationId?: number | null
  gitHubRepositoryId?: number | null
  gitHubRepositoryFullName?: string | null
  autoDeployEnabled?: boolean
  autoDeployBranch?: string | null
  useInternalRegistry?: boolean
  effectiveTargetRepository?: string | null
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

export function isApplicationGitSource(value: unknown): value is ApplicationGitSource {
  return isObject(value) &&
    typeof value.repositoryUrl === 'string' &&
    typeof value.defaultRef === 'string' &&
    typeof value.dockerfilePath === 'string' &&
    typeof value.buildContext === 'string' &&
    typeof value.targetRepository === 'string' &&
    isNullableString(value.registryCredentialId) &&
    typeof value.hasGitCredentials === 'boolean' &&
    isNullableString(value.gitUsername) &&
    typeof value.createdAt === 'number' &&
    typeof value.updatedAt === 'number'
}

function isGitBuildSummary(value: unknown): value is GitBuildSummary {
  return isObject(value) &&
    typeof value.id === 'string' &&
    typeof value.swarmId === 'string' &&
    typeof value.applicationName === 'string' &&
    typeof value.repositoryUrl === 'string' &&
    typeof value.requestedRef === 'string' &&
    isNullableString(value.resolvedCommit) &&
    typeof value.dockerfilePath === 'string' &&
    typeof value.buildContext === 'string' &&
    typeof value.targetRepository === 'string' &&
    isNullableString(value.registryCredentialId) &&
    isNullableString(value.registryCredentialName) &&
    typeof value.status === 'string' &&
    typeof value.currentStage === 'string' &&
    isNullableString(value.failedStage) &&
    isNullableString(value.imageDigest) &&
    isNullableString(value.imageReference) &&
    isNullableString(value.serviceId) &&
    isNullableString(value.errorMessage) &&
    typeof value.createdAt === 'number' &&
    isNullableNumber(value.startedAt) &&
    isNullableNumber(value.finishedAt)
}

function isGitBuild(value: unknown): value is GitBuild {
  return isGitBuildSummary(value) &&
    typeof (value as unknown as Record<string, unknown>).logs === 'string' &&
    typeof (value as unknown as Record<string, unknown>).logTruncated === 'boolean'
}

function isBuilderStatus(value: unknown): value is BuilderStatus {
  return isObject(value) &&
    typeof value.configured === 'boolean' &&
    typeof value.reachable === 'boolean' &&
    typeof value.mode === 'string' &&
    (value.engineVersion === undefined || isNullableString(value.engineVersion)) &&
    (value.error === undefined || isNullableString(value.error))
}

async function parseError(response: Response): Promise<ApplicationRequestError> {
  if (response.status === 401) {
    return new ApplicationRequestError(401, 'Your session expired. Sign in again and retry.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  return new ApplicationRequestError(response.status, detail || 'UnHost could not complete this request. Try again.')
}

async function gitBuildRequest(
  path: string,
  target: SwarmTarget,
  init?: RequestInit,
  timeoutMs: number | null = 60_000,
): Promise<Response> {
  const { prefix, swarmId } = swarmRequest(target)
  const query = new URLSearchParams({ swarmId })
  const response = await request(prefix + 'docker/' + path + '?' + query, init, timeoutMs)
  if (response.ok) return response
  throw await parseError(response)
}

export async function getBuilderStatus(signal?: AbortSignal): Promise<BuilderStatus> {
  const response = await request('builder', { signal })
  if (!response.ok) throw await parseError(response)
  const value: unknown = await response.json()
  if (!isBuilderStatus(value)) {
    throw new Error('UnHost returned an unexpected builder status response.')
  }
  return {
    configured: value.configured,
    reachable: value.reachable,
    mode: value.mode,
    engineVersion: value.engineVersion ?? null,
    error: value.error ?? null,
  }
}

export async function deployGitApplication(
  target: SwarmTarget,
  input: CreateGitApplicationInput,
): Promise<GitBuild> {
  const body: Record<string, unknown> = {
    name: input.name,
    kind: input.kind,
    replicas: input.replicas,
    repositoryUrl: input.repositoryUrl,
    gitRef: input.gitRef,
    dockerfilePath: input.dockerfilePath || 'Dockerfile',
    buildContext: input.buildContext || '.',
    targetRepository: input.targetRepository?.trim() || null,
  }
  if (input.registryCredentialId) body.registryCredentialId = input.registryCredentialId
  if (input.gitUsername) body.gitUsername = input.gitUsername
  if (input.gitToken) body.gitToken = input.gitToken
  if (input.environmentVariables?.length) body.environmentVariables = input.environmentVariables
  if (input.secrets?.length) {
    body.secrets = input.secrets.map(secret => ({
      name: secret.name,
      value: secret.value,
      ...(secret.target ? { target: secret.target } : {}),
    }))
  }
  if (input.volumes?.length) {
    body.storageNodeId = input.storageNodeId ?? null
    body.volumes = input.volumes.map(volume => ({
      volumeName: volume.volumeName,
      mountPath: volume.mountPath,
      readOnly: Boolean(volume.readOnly),
    }))
  }
  if (input.gitHubAppId) {
    body.gitHubAppId = input.gitHubAppId
    body.gitHubInstallationId = input.gitHubInstallationId ?? null
    body.gitHubRepositoryId = input.gitHubRepositoryId ?? null
    body.gitHubRepositoryFullName = input.gitHubRepositoryFullName ?? null
    body.autoDeployEnabled = Boolean(input.autoDeployEnabled)
    body.autoDeployBranch = input.autoDeployBranch || null
  }

  const response = await gitBuildRequest('git-builds/deploy', target, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  })
  const value: unknown = await response.json()
  if (!isGitBuild(value)) {
    throw new Error('UnHost returned an unexpected Git build response.')
  }
  return value
}

export async function upsertApplicationGitSource(
  target: SwarmTarget,
  serviceId: string,
  input: UpsertApplicationGitSourceInput,
): Promise<ApplicationGitSource> {
  const body: Record<string, unknown> = {
    repositoryUrl: input.repositoryUrl,
    defaultRef: input.defaultRef,
    dockerfilePath: input.dockerfilePath || 'Dockerfile',
    buildContext: input.buildContext || '.',
    targetRepository: input.targetRepository?.trim() || null,
    registryCredentialId: input.registryCredentialId || null,
    clearGitCredentials: Boolean(input.clearGitCredentials),
  }
  if (input.gitHubAppId) {
    body.gitHubAppId = input.gitHubAppId
    body.gitHubInstallationId = input.gitHubInstallationId ?? null
    body.gitHubRepositoryId = input.gitHubRepositoryId ?? null
    body.gitHubRepositoryFullName = input.gitHubRepositoryFullName ?? null
    body.autoDeployEnabled = Boolean(input.autoDeployEnabled)
    body.autoDeployBranch = input.autoDeployBranch || null
  } else if (!input.clearGitCredentials) {
    if (input.gitUsername) body.gitUsername = input.gitUsername
    if (input.gitToken) body.gitToken = input.gitToken
  }

  const response = await gitBuildRequest(
    `service/${encodeURIComponent(serviceId)}/git-source`,
    target,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    },
  )
  const value: unknown = await response.json()
  if (!isApplicationGitSource(value)) {
    throw new Error('UnHost returned an unexpected Git source response.')
  }
  return value
}

export async function removeApplicationGitSource(
  target: SwarmTarget,
  serviceId: string,
): Promise<void> {
  await gitBuildRequest(`service/${encodeURIComponent(serviceId)}/git-source`, target, {
    method: 'DELETE',
  })
}

export async function listApplicationBuilds(
  target: SwarmTarget,
  serviceId: string,
  signal?: AbortSignal,
): Promise<GitBuildSummary[]> {
  const response = await gitBuildRequest(`service/${encodeURIComponent(serviceId)}/builds`, target, { signal })
  const value: unknown = await response.json()
  if (!Array.isArray(value) || !value.every(isGitBuildSummary)) {
    throw new Error('UnHost returned an unexpected Git builds response.')
  }
  return value
}

export async function triggerApplicationBuild(
  target: SwarmTarget,
  serviceId: string,
  gitRef?: string,
): Promise<GitBuild> {
  const response = await gitBuildRequest(
    `service/${encodeURIComponent(serviceId)}/builds`,
    target,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(gitRef ? { gitRef } : {}),
    },
  )
  const value: unknown = await response.json()
  if (!isGitBuild(value)) {
    throw new Error('UnHost returned an unexpected Git build response.')
  }
  return value
}

export async function getGitBuild(
  target: SwarmTarget,
  buildId: string,
  signal?: AbortSignal,
): Promise<GitBuild> {
  const response = await gitBuildRequest(`git-builds/${encodeURIComponent(buildId)}`, target, { signal })
  const value: unknown = await response.json()
  if (!isGitBuild(value)) {
    throw new Error('UnHost returned an unexpected Git build response.')
  }
  return value
}

export async function cancelGitBuild(
  target: SwarmTarget,
  buildId: string,
): Promise<GitBuild> {
  const response = await gitBuildRequest(`git-builds/${encodeURIComponent(buildId)}/cancel`, target, {
    method: 'POST',
  })
  const value: unknown = await response.json()
  if (!isGitBuild(value)) {
    throw new Error('UnHost returned an unexpected Git build response.')
  }
  return value
}

export async function streamGitBuild(
  options: { target: SwarmTarget; buildId: string; signal: AbortSignal },
  onEvent: (event: GitBuildStreamEvent) => void,
): Promise<void> {
  const { target, buildId, signal } = options
  const response = await gitBuildRequest(
    `git-builds/${encodeURIComponent(buildId)}/stream`,
    target,
    { headers: { Accept: 'text/event-stream' }, signal },
    null,
  )
  if (!response.body || !response.headers.get('Content-Type')?.includes('text/event-stream')) {
    throw new Error('UnHost did not return a build stream.')
  }

  const reader = response.body.getReader()
  const decoder = new TextDecoder()
  let line = ''
  let previousCR = false
  let event = ''
  let data: string[] = []

  function flushEvent() {
    if (!event || !data.length) {
      event = ''
      data = []
      return
    }
    const raw = data.join('\n')
    const parsed: unknown = JSON.parse(raw)
    if (event === 'snapshot' && isGitBuild(parsed)) {
      onEvent({ kind: 'snapshot', build: parsed })
    } else if (event === 'done' && isGitBuild(parsed)) {
      onEvent({ kind: 'done', build: parsed })
    } else if (event === 'log' && isObject(parsed) && typeof parsed.stage === 'string' && typeof parsed.text === 'string') {
      onEvent({ kind: 'log', log: { stage: parsed.stage, text: parsed.text } })
    } else if (event === 'stage' && isObject(parsed) && typeof parsed.status === 'string' && typeof parsed.currentStage === 'string') {
      onEvent({
        kind: 'stage',
        stage: {
          status: parsed.status,
          currentStage: parsed.currentStage,
          resolvedCommit: typeof parsed.resolvedCommit === 'string' ? parsed.resolvedCommit : null,
          imageDigest: typeof parsed.imageDigest === 'string' ? parsed.imageDigest : null,
          imageReference: typeof parsed.imageReference === 'string' ? parsed.imageReference : null,
          serviceId: typeof parsed.serviceId === 'string' ? parsed.serviceId : null,
          failedStage: typeof parsed.failedStage === 'string' ? parsed.failedStage : null,
          errorMessage: typeof parsed.errorMessage === 'string' ? parsed.errorMessage : null,
          startedAt: typeof parsed.startedAt === 'number' ? parsed.startedAt : null,
          finishedAt: typeof parsed.finishedAt === 'number' ? parsed.finishedAt : null,
        },
      })
    }
    event = ''
    data = []
  }

  function processLine() {
    if (!line) {
      flushEvent()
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
        if (char === '\r' || (char === '\n' && !previousCR)) processLine()
        else if (char !== '\n') line += char
        previousCR = char === '\r'
      }
    }
    if (line) processLine()
    flushEvent()
  } finally {
    await reader.cancel().catch(() => undefined)
    reader.releaseLock()
  }
}
