import { request } from './auth'
import { swarmRequest, type SwarmTarget } from './target'
import { ApplicationRequestError } from './applications'

export type DeploymentStatus = 'deploying' | 'succeeded' | 'failed' | 'superseded'
export type DeploymentRecoveryStatus = 'none' | 'recovering' | 'succeeded' | 'failed' | 'skipped' | 'superseded'

export interface DeploymentEnvironmentVariable {
  name: string
  value: string
}

export interface DeploymentSecretReference {
  name: string
  target: string
  mountPath: string
  version: number
  secretId: string
}

export interface ApplicationDeployment {
  id: string
  swarmId: string
  applicationName: string
  serviceId: string | null
  configVersion: number
  trigger: string
  image: string | null
  imageDigest: string | null
  gitCommit: string | null
  gitRef: string | null
  gitBuildId: string | null
  registryCredentialId: string | null
  sourceDeploymentId: string | null
  sourceConfigVersion: number | null
  status: DeploymentStatus
  isLastWorking: boolean
  failureReason: string | null
  recoveryStatus: DeploymentRecoveryStatus
  recoveryTargetDeploymentId: string | null
  recoveryTargetConfigVersion: number | null
  recoveryMessage: string | null
  notes: string | null
  environmentVariables: DeploymentEnvironmentVariable[]
  secrets: DeploymentSecretReference[]
  desiredReplicas: number
  createdAt: number
  finishedAt: number | null
  recoveredAt: number | null
}

export interface ApplicationDeploymentHistory {
  latestDeployment: ApplicationDeployment | null
  lastWorkingDeployment: ApplicationDeployment | null
  deployments: ApplicationDeployment[]
}

export interface RedeployDeploymentResult {
  deployment: ApplicationDeployment
  warnings: string[] | null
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

function isDeploymentStatus(value: unknown): value is DeploymentStatus {
  return value === 'deploying' || value === 'succeeded' || value === 'failed' || value === 'superseded'
}

function isRecoveryStatus(value: unknown): value is DeploymentRecoveryStatus {
  return value === 'none' || value === 'recovering' || value === 'succeeded' ||
    value === 'failed' || value === 'skipped' || value === 'superseded'
}

function isDeploymentEnv(value: unknown): value is DeploymentEnvironmentVariable {
  return isObject(value) && typeof value.name === 'string' && typeof value.value === 'string'
}

function isDeploymentSecretRef(value: unknown): value is DeploymentSecretReference {
  return isObject(value) &&
    typeof value.name === 'string' &&
    typeof value.target === 'string' &&
    typeof value.mountPath === 'string' &&
    typeof value.version === 'number' &&
    typeof value.secretId === 'string'
}

export function isApplicationDeployment(value: unknown): value is ApplicationDeployment {
  return isObject(value) &&
    typeof value.id === 'string' &&
    typeof value.swarmId === 'string' &&
    typeof value.applicationName === 'string' &&
    isNullableString(value.serviceId) &&
    typeof value.configVersion === 'number' &&
    typeof value.trigger === 'string' &&
    isNullableString(value.image) &&
    isNullableString(value.imageDigest) &&
    isNullableString(value.gitCommit) &&
    isNullableString(value.gitRef) &&
    isNullableString(value.gitBuildId) &&
    isNullableString(value.registryCredentialId) &&
    isNullableString(value.sourceDeploymentId) &&
    isNullableNumber(value.sourceConfigVersion) &&
    isDeploymentStatus(value.status) &&
    typeof value.isLastWorking === 'boolean' &&
    isNullableString(value.failureReason) &&
    isRecoveryStatus(value.recoveryStatus) &&
    isNullableString(value.recoveryTargetDeploymentId) &&
    isNullableNumber(value.recoveryTargetConfigVersion) &&
    isNullableString(value.recoveryMessage) &&
    isNullableString(value.notes) &&
    Array.isArray(value.environmentVariables) && value.environmentVariables.every(isDeploymentEnv) &&
    Array.isArray(value.secrets) && value.secrets.every(isDeploymentSecretRef) &&
    typeof value.desiredReplicas === 'number' &&
    typeof value.createdAt === 'number' &&
    isNullableNumber(value.finishedAt) &&
    isNullableNumber(value.recoveredAt)
}

function isDeploymentHistory(value: unknown): value is ApplicationDeploymentHistory {
  return isObject(value) &&
    (value.latestDeployment === null || isApplicationDeployment(value.latestDeployment)) &&
    (value.lastWorkingDeployment === null || isApplicationDeployment(value.lastWorkingDeployment)) &&
    Array.isArray(value.deployments) && value.deployments.every(isApplicationDeployment)
}

async function deploymentRequest(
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
    throw new ApplicationRequestError(401, 'Your session expired. Sign in again and retry.')
  }
  const problem: unknown = await response.json().catch(() => null)
  const detail = isObject(problem) && typeof problem.detail === 'string' ? problem.detail.trim() : ''
  throw new ApplicationRequestError(response.status, detail || 'UnHost could not complete this request. Try again.')
}

export async function listApplicationDeployments(
  target: SwarmTarget,
  serviceId: string,
  signal?: AbortSignal,
): Promise<ApplicationDeploymentHistory> {
  const response = await deploymentRequest(
    `service/${encodeURIComponent(serviceId)}/deployments`,
    target,
    { signal },
  )
  const value: unknown = await response.json()
  if (!isDeploymentHistory(value)) {
    throw new Error('UnHost returned an unexpected deployment history response.')
  }
  return value
}

export async function getApplicationDeployment(
  target: SwarmTarget,
  serviceId: string,
  deploymentId: string,
  signal?: AbortSignal,
): Promise<ApplicationDeployment> {
  const response = await deploymentRequest(
    `service/${encodeURIComponent(serviceId)}/deployments/${encodeURIComponent(deploymentId)}`,
    target,
    { signal },
  )
  const value: unknown = await response.json()
  if (!isApplicationDeployment(value)) {
    throw new Error('UnHost returned an unexpected deployment response.')
  }
  return value
}

export async function redeployApplicationDeployment(
  target: SwarmTarget,
  serviceId: string,
  deploymentId: string,
  version: number,
  options?: { keepCurrentSecrets?: boolean },
): Promise<RedeployDeploymentResult> {
  const response = await deploymentRequest(
    `service/${encodeURIComponent(serviceId)}/deployments/${encodeURIComponent(deploymentId)}/redeploy`,
    target,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ keepCurrentSecrets: Boolean(options?.keepCurrentSecrets) }),
    },
    { version: String(version) },
  )
  const value: unknown = await response.json()
  if (
    !isObject(value) ||
    !isApplicationDeployment(value.deployment) ||
    (value.warnings !== null && value.warnings !== undefined &&
      (!Array.isArray(value.warnings) || !value.warnings.every(item => typeof item === 'string')))
  ) {
    throw new Error('UnHost returned an unexpected redeploy response.')
  }
  return {
    deployment: value.deployment,
    warnings: Array.isArray(value.warnings) ? value.warnings : null,
  }
}
