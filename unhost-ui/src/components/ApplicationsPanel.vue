<script setup lang="ts">
import { workspaceLink, type SwarmTarget } from '@/lib/target'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { Check, Copy, RefreshCw, Plus, Trash2, Waypoints } from '@lucide/vue'
import ApplicationLogs from './ApplicationLogs.vue'
import ApplicationSettings from './ApplicationSettings.vue'
import ApplicationDeployments from './ApplicationDeployments.vue'
import ApplicationGitBuild from './ApplicationGitBuild.vue'
import ApplicationStorage from './ApplicationStorage.vue'
import ClusterVolumesPanel from './ClusterVolumesPanel.vue'
import GitBuildProgress from './GitBuildProgress.vue'
import ServiceTasks from './ServiceTasks.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Select, type SelectOption } from '@/components/ui/select'
import {
  ApplicationRequestError, deployApplication, inspectApplication, listApplications, removeApplication,
  restartApplication, scaleApplication, updateApplicationImage,
} from '@/lib/applications'
import type { Application, ApplicationKind, EnvironmentVariable, InitialSecret } from '@/lib/applications'
import { copyText } from '@/lib/clipboard'
import { getCluster, type ClusterNode, type LocalCluster } from '@/lib/cluster'
import {
  cancelGitBuild, deployGitApplication, getBuilderStatus, getGitBuild, streamGitBuild,
  type BuilderStatus, type GitBuild,
} from '@/lib/gitBuilds'
import {
  listGitHubApps, listGitHubBranches, listGitHubDockerfiles, listGitHubRepositories,
  type GitHubAppConnection, type GitHubBranch, type GitHubDockerfileLocation, type GitHubRepository,
} from '@/lib/github'
import { listRegistries, type RegistryCredential } from '@/lib/registries'
import { listSwarmVolumes, type SwarmVolume, type VolumeMountInput } from '@/lib/volumes'

const props = defineProps<{ swarmId: SwarmTarget; cluster: LocalCluster | null }>()
const applications = ref<Application[]>([])
const selectedId = ref<string | null>(null)
const selected = ref<Application | null>(null)
const loading = ref(false)
const inspecting = ref(false)
const listError = ref('')
const inspectError = ref('')
const deployError = ref('')
const actionError = ref('')
const actionConflict = ref(false)
const copyStatus = ref('')
const deploying = ref(false)
const deployOpen = ref(false)
const deploySourceMode = ref<'image' | 'git'>('image')
const inspectMissing = ref(false)
const name = ref('')
const image = ref('')
const registryCredentialId = ref('')
const gitRepoUrl = ref('')
const gitRef = ref('main')
const gitDockerfilePath = ref('Dockerfile')
const gitBuildContext = ref('.')
const gitTargetRepository = ref('')
const gitUsername = ref('')
const gitToken = ref('')
const gitSourceProvider = ref<'manual' | 'github'>('github')
const deployGitHubApps = ref<GitHubAppConnection[]>([])
const deployGitHubAppsLoading = ref(false)
const deployGitHubAppsError = ref('')
const deployGitHubAppId = ref('')
const deployGitHubRepos = ref<GitHubRepository[]>([])
const deployGitHubReposLoading = ref(false)
const deployGitHubReposError = ref('')
const deployGitHubRepoKey = ref('')
const deployGitHubBranches = ref<GitHubBranch[]>([])
const deployGitHubBranchesLoading = ref(false)
const deployGitHubDockerfiles = ref<GitHubDockerfileLocation[]>([])
const deployGitHubDockerfilesLoading = ref(false)
const deployGitHubDockerfilesTruncated = ref(false)
const deployCustomDockerfile = ref(false)
const CUSTOM_DOCKERFILE_VALUE = '__custom__'
let deployDockerfileEditVersion = 0
const deployAutoDeployEnabled = ref(false)
const deployAutoDeployBranch = ref('main')
const gitBuilderStatus = ref<BuilderStatus | null>(null)
const deploySelectedGitHubRepo = computed(() => {
  if (!deployGitHubRepoKey.value) return null
  return deployGitHubRepos.value.find(r => `${r.installationId}:${r.id}` === deployGitHubRepoKey.value) ?? null
})
const deployGitHubAppOptions = computed<SelectOption[]>(() =>
  deployGitHubApps.value.map(app => ({
    value: app.id,
    label: `@${app.ownerLogin}`,
    description: app.name,
  })),
)
const deployGitHubRepoOptions = computed<SelectOption[]>(() =>
  deployGitHubRepos.value.map(repo => ({
    value: `${repo.installationId}:${repo.id}`,
    label: repo.fullName,
    description: repo.private ? 'private' : 'public',
  })),
)
const deployGitHubBranchOptions = computed<SelectOption[]>(() =>
  deployGitHubBranches.value.map(branch => ({
    value: branch.name,
    label: branch.name,
    description: branch.protected ? 'protected' : undefined,
  })),
)
const deployDockerfileOptions = computed<SelectOption[]>(() => [
  ...deployGitHubDockerfiles.value.map(item => ({
    value: item.path,
    label: item.path,
    description: `context: ${item.suggestedBuildContext}`,
  })),
  { value: CUSTOM_DOCKERFILE_VALUE, label: 'Custom path…', description: 'manual' },
])
function contextRelativeDockerfilePath(repoRelativePath: string, suggestedContext: string): string {
  if (suggestedContext === '.') return repoRelativePath
  const prefix = suggestedContext.replace(/\/+$/, '') + '/'
  return repoRelativePath.startsWith(prefix) ? repoRelativePath.slice(prefix.length) : repoRelativePath
}

function resolveRepoRelativeDockerfilePath(dockerfile: string, context: string): string {
  const cleanFile = dockerfile.trim().replace(/^\/+/, '')
  const cleanContext = context.trim().replace(/^\/+|\/+$/g, '')
  if (!cleanContext || cleanContext === '.') return cleanFile
  return `${cleanContext}/${cleanFile}`
}

const deployDockerfileSelectValue = computed(() => {
  if (!deployCustomDockerfile.value) {
    const repoPath = resolveRepoRelativeDockerfilePath(gitDockerfilePath.value, gitBuildContext.value)
    if (deployGitHubDockerfiles.value.some(d => d.path === repoPath)) {
      return repoPath
    }
  }
  return CUSTOM_DOCKERFILE_VALUE
})
const registryOptions = computed<SelectOption[]>(() => [
  { value: '', label: 'Public (no credential)' },
  ...registries.value.map(registry => ({
    value: registry.id,
    label: registry.name,
    description: registry.serverAddress,
  })),
])
const storageNodeOptions = computed<SelectOption[]>(() =>
  clusterNodes.value.map(node => ({
    value: node.id,
    label: node.hostname,
    description: `${node.role} · ${node.readiness}`,
  })),
)
const deployGitBuild = ref<GitBuild | null>(null)
const cancelingDeployBuild = ref(false)
const registries = ref<RegistryCredential[]>([])
const registriesError = ref('')
const kinds: ApplicationKind[] = ['web', 'worker']
const kind = ref<ApplicationKind>('web')
const replicas = ref<string | number>(1)
interface DraftDeployEnv { id: number; name: string; value: string }
interface DraftDeploySecret { id: number; name: string; target: string; value: string; multiline: boolean }
interface DraftDeployVolume { id: number; volumeName: string; mountPath: string; readOnly: boolean }
let nextDeployRowId = 1
const deploySettingsOpen = ref(false)
const deployEnvRows = ref<DraftDeployEnv[]>([])
const deploySecretRows = ref<DraftDeploySecret[]>([])
const deployStorageOpen = ref(false)
const deployStorageNodeId = ref('')
const deployVolumeRows = ref<DraftDeployVolume[]>([])
const remoteNodes = ref<ClusterNode[]>([])
const clusterVolumes = ref<SwarmVolume[]>([])
const volumesLoading = ref(false)
const volumesError = ref('')
const clusterNodes = computed<ClusterNode[]>(() => props.cluster?.nodes ?? remoteNodes.value)
const detachedVolumes = computed(() => clusterVolumes.value.filter(v => !v.attachedServiceId))
const deployHasWritableVolume = computed(() =>
  deployVolumeRows.value.some(row => (row.volumeName.trim() || row.mountPath.trim()) && !row.readOnly),
)
const configuredInitialStorageLabel = computed(() => {
  const count = deployVolumeRows.value.filter(row => row.volumeName.trim() || row.mountPath.trim()).length
  return count > 0 ? ` (${count} ${count === 1 ? 'volume' : 'volumes'} configured)` : ''
})
const desired = ref<string | number>('')
const updateOpen = ref(false)
const updateImage = ref('')
const updateRegistryId = ref('')
const updateVersion = ref<number | null>(null)
const updating = ref(false)
const updateError = ref('')
const pending = ref(false)
const confirming = ref(false)
const pendingRestarts = new Map<string, string>()
const retryingRestart = ref(false)
const isDeployGitRunning = computed(() =>
  deployGitBuild.value !== null &&
  (deployGitBuild.value.status === 'queued' || deployGitBuild.value.status === 'running'),
)
const busy = computed(() => pending.value || deploying.value || updating.value || isDeployGitRunning.value)
const selectedRegistry = computed(() => {
  const id = selected.value?.registryCredentialId
  return id ? registries.value.find(item => item.id === id) ?? null : null
})
const hasLiveService = computed(() => {
  const status = selected.value?.rolloutStatus
  return status !== 'pending' && status !== 'missing' && status !== 'removing'
})
const managedApplications = computed(() => applications.value.filter(item => item.managed))
const externalServices = computed(() => applications.value.filter(item => !item.managed))
const isSelectedJob = computed(() =>
  selected.value?.serviceMode === 'replicated-job' || selected.value?.serviceMode === 'global-job',
)

function serviceModeLabel(mode: Application['serviceMode']) {
  switch (mode) {
    case 'replicated': return 'Replicated'
    case 'global': return 'Global'
    case 'replicated-job': return 'Replicated job'
    case 'global-job': return 'Global job'
    default: return 'Unknown mode'
  }
}

let listRequest: AbortController | undefined
let inspectRequest: AbortController | undefined
let registriesRequest: AbortController | undefined
let volumesRequest: AbortController | undefined
let deployBuildStream: AbortController | undefined
let deployBuilderRequest: AbortController | undefined
let deployGitHubAppsRequest: AbortController | undefined
let deployGitHubReposRequest: AbortController | undefined
let deployGitHubBranchesRequest: AbortController | undefined
let deployGitHubDockerfilesRequest: AbortController | undefined
let active = true
let hasLoaded = false
let copyTimer: ReturnType<typeof setTimeout> | undefined
let copyAttempt = 0
let updateFormAttempt = 0
let pollTimer: ReturnType<typeof setTimeout> | undefined

function clearCopiedState() {
  copyAttempt++
  clearTimeout(copyTimer)
  copyStatus.value = ''
}

function message(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function replicaCount(value: string | number) {
  const count = Number(value)
  return value !== '' && Number.isSafeInteger(count) && count >= 0 ? count : null
}

function isTransitioning(application: Application) {
  if (application.serviceMode === 'replicated-job' || application.serviceMode === 'global-job') {
    return (
      application.rolloutStatus !== 'completed' ||
      (application.runningReplicas ?? 0) > 0 ||
      (application.desiredReplicas !== null && (application.completedTasks ?? 0) < application.desiredReplicas)
    )
  }
  return (
    application.rolloutStatus === 'deploying' ||
    application.rolloutStatus === 'waiting' ||
    application.rolloutStatus === 'updating' ||
    application.rolloutStatus === 'rollback_started' ||
    application.latestDeployment?.status === 'deploying' ||
    application.latestDeployment?.recoveryStatus === 'recovering' ||
    (application.settings !== undefined && application.settings !== null && !application.settings.inSync) ||
    (application.desiredReplicas !== null && application.runningReplicas !== application.desiredReplicas)
  )
}

function schedulePoll() {
  clearTimeout(pollTimer)
  pollTimer = undefined
  if (!active || document.hidden) return
  const transitioning =
    applications.value.some(isTransitioning) || (selected.value ? isTransitioning(selected.value) : false)
  pollTimer = setTimeout(() => {
    if (!active || document.hidden) return
    if (busy.value || loading.value || inspecting.value) {
      schedulePoll()
      return
    }
    void refresh(true)
  }, transitioning ? 3000 : 5000)
}

function onVisibilityChange() {
  if (document.hidden) {
    clearTimeout(pollTimer)
    pollTimer = undefined
  } else if (active && !busy.value && !loading.value && !inspecting.value) {
    void refresh(true)
  }
}

async function refreshRegistries() {
  registriesRequest?.abort()
  const request = new AbortController()
  registriesRequest = request
  registriesError.value = ''
  try {
    const items = await listRegistries(request.signal)
    if (!request.signal.aborted && active) registries.value = items
  } catch (cause) {
    if (!request.signal.aborted && active) {
      registriesError.value = message(cause)
    }
  }
}

async function refreshList(silent = false) {
  listRequest?.abort()
  const request = new AbortController()
  listRequest = request
  if (!silent) loading.value = true
  listError.value = ''
  try {
    const items = await listApplications(props.swarmId, request.signal)
    if (request.signal.aborted) return
    applications.value = items
    if (!hasLoaded && !items.length) deployOpen.value = true
    hasLoaded = true
    const first = items[0]
    if (first && !selectedId.value) await inspect(first.id, silent)
  } catch (cause) {
    if (!request.signal.aborted) listError.value = message(cause)
  } finally {
    if (listRequest === request) loading.value = false
  }
}

async function inspect(id: string, silent = false) {
  inspectRequest?.abort()
  const request = new AbortController()
  inspectRequest = request
  if (selectedId.value !== id) {
    selectedId.value = id
    selected.value = null
    confirming.value = false
    updateOpen.value = false
    updateError.value = ''
    actionError.value = ''
    actionConflict.value = false
    clearCopiedState()
    desired.value = ''
    retryingRestart.value = pendingRestarts.has(id)
  }
  if (!silent) inspecting.value = true
  inspectError.value = ''
  inspectMissing.value = false
  try {
    const application = await inspectApplication(props.swarmId, id, request.signal)
    if (request.signal.aborted) return
    const versionChanged = selected.value !== null &&
      selected.value.id === application.id &&
      selected.value.version !== application.version
    if (versionChanged && actionConflict.value && !pendingRestarts.has(application.id)) {
      actionError.value = ''
      actionConflict.value = false
    }
    if (!selected.value || desired.value === (selected.value.desiredReplicas ?? '') || (!silent && versionChanged)) {
      desired.value = application.desiredReplicas ?? ''
    }
    if (selectedId.value === id && application.id !== id) {
      selectedId.value = application.id
    }
    if (!silent) {
      if (application.registryCredentialId && !registries.value.some(r => r.id === application.registryCredentialId)) {
        void refreshRegistries()
      }
      if (updateOpen.value) {
        if (application.version !== updateVersion.value) {
          updateImage.value = application.image ?? ''
          updateRegistryId.value = application.registryCredentialId ?? ''
          updateVersion.value = application.version ?? null
        }
        updateError.value = ''
      }
    }
    selected.value = application
  } catch (cause) {
    if (request.signal.aborted) return
    if (cause instanceof ApplicationRequestError && cause.status === 404) {
      selected.value = null
      inspectMissing.value = true
    }
    inspectError.value = message(cause)
  } finally {
    if (inspectRequest === request) inspecting.value = false
  }
}

function clearSelection() {
  inspectRequest?.abort()
  selectedId.value = null
  selected.value = null
  confirming.value = false
  updateOpen.value = false
  updateError.value = ''
  inspecting.value = false
  inspectError.value = ''
  inspectMissing.value = false
  clearCopiedState()
}

async function refreshVolumes(silent = false) {
  volumesRequest?.abort()
  const request = new AbortController()
  volumesRequest = request
  if (!silent) volumesLoading.value = true
  volumesError.value = ''
  try {
    const items = await listSwarmVolumes(props.swarmId, request.signal)
    if (!request.signal.aborted && active) clusterVolumes.value = items
  } catch (cause) {
    if (!request.signal.aborted && active) volumesError.value = message(cause)
  } finally {
    if (volumesRequest === request) volumesLoading.value = false
  }
}

async function refreshRemoteClusterNodes() {
  if (props.cluster !== null || typeof props.swarmId === 'string') {
    remoteNodes.value = []
    return
  }
  try {
    const remote = await getCluster(props.swarmId.agent)
    if (active) remoteNodes.value = remote.nodes
  } catch {
    // Non-fatal: node dropdown still renders any existing storage node IDs.
  }
}

async function refresh(silent = false) {
  clearTimeout(pollTimer)
  pollTimer = undefined
  try {
    await Promise.all([
      refreshList(silent),
      refreshVolumes(silent),
      selectedId.value ? inspect(selectedId.value, silent) : undefined,
      !silent && props.cluster === null ? refreshRemoteClusterNodes() : undefined,
    ])
  } finally {
    schedulePoll()
  }
}

function clearDeploySecrets() {
  gitToken.value = ''
  for (const row of deploySecretRows.value) {
    row.value = ''
  }
  deploySecretRows.value = []
}

function resumeDeployGitHubSelection() {
  if (!deployOpen.value || deploySourceMode.value !== 'git' || gitSourceProvider.value !== 'github') return
  if (!deployGitHubApps.value.length && !deployGitHubAppsLoading.value) {
    void loadDeployGitHubApps()
  } else if (!deployGitHubAppId.value && deployGitHubApps.value.length === 1) {
    deployGitHubAppId.value = deployGitHubApps.value[0]!.id
    void loadDeployGitHubRepos()
  } else if (deployGitHubAppId.value && !deployGitHubRepos.value.length && !deployGitHubReposLoading.value) {
    void loadDeployGitHubRepos()
  } else if (deploySelectedGitHubRepo.value && !deployGitHubBranches.value.length && !deployGitHubBranchesLoading.value) {
    void loadDeployGitHubBranches()
  } else if (
    deploySelectedGitHubRepo.value &&
    !deployGitHubDockerfiles.value.length &&
    !deployCustomDockerfile.value &&
    !deployGitHubDockerfilesLoading.value
  ) {
    void loadDeployGitHubDockerfiles()
  }
}

function selectDeploySourceMode(mode: 'image' | 'git') {
  if (isDeployGitRunning.value) return
  deploySourceMode.value = mode
  deployError.value = ''
  if (mode !== 'git') {
    deployGitHubReposRequest?.abort()
    deployGitHubBranchesRequest?.abort()
    deployGitHubDockerfilesRequest?.abort()
    deployGitHubReposLoading.value = false
    deployGitHubBranchesLoading.value = false
    deployGitHubDockerfilesLoading.value = false
    return
  }
  if (!gitBuilderStatus.value) {
    void loadDeployBuilderStatus()
  }
  if (!deployGitHubApps.value.length && !deployGitHubAppsLoading.value) {
    void loadDeployGitHubApps()
  } else {
    resumeDeployGitHubSelection()
  }
}

async function loadDeployGitHubApps() {
  deployGitHubAppsRequest?.abort()
  const controller = new AbortController()
  deployGitHubAppsRequest = controller
  deployGitHubAppsLoading.value = true
  deployGitHubAppsError.value = ''
  try {
    const items = await listGitHubApps(controller.signal)
    if (controller.signal.aborted || !active) return
    deployGitHubApps.value = items
    if (gitSourceProvider.value === 'github' && !deployGitHubAppId.value && items.length === 1) {
      deployGitHubAppId.value = items[0]!.id
      void loadDeployGitHubRepos()
    }
  } catch (cause) {
    if (!controller.signal.aborted && active) deployGitHubAppsError.value = message(cause)
  } finally {
    if (deployGitHubAppsRequest === controller) deployGitHubAppsLoading.value = false
  }
}

async function loadDeployGitHubRepos() {
  deployGitHubReposRequest?.abort()
  deployGitHubBranchesRequest?.abort()
  deployGitHubDockerfilesRequest?.abort()
  deployGitHubRepos.value = []
  deployGitHubBranches.value = []
  deployGitHubDockerfiles.value = []
  deployGitHubDockerfilesTruncated.value = false
  deployCustomDockerfile.value = false
  deployGitHubRepoKey.value = ''
  deployGitHubReposError.value = ''
  if (!deployGitHubAppId.value) {
    return
  }
  const controller = new AbortController()
  deployGitHubReposRequest = controller
  deployGitHubReposLoading.value = true
  try {
    const items = await listGitHubRepositories(deployGitHubAppId.value, undefined, controller.signal)
    if (!controller.signal.aborted && active) deployGitHubRepos.value = items
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      deployGitHubReposError.value = message(cause)
      deployGitHubRepos.value = []
    }
  } finally {
    if (deployGitHubReposRequest === controller) deployGitHubReposLoading.value = false
  }
}

function markDeployDockerfileManuallyEdited() {
  deployDockerfileEditVersion++
  if (deployGitHubDockerfilesRequest) {
    deployGitHubDockerfilesRequest.abort()
    deployGitHubDockerfilesRequest = undefined
    deployGitHubDockerfilesLoading.value = false
  }
}

async function loadDeployGitHubDockerfiles(refName?: string) {
  deployGitHubDockerfilesRequest?.abort()
  deployGitHubDockerfiles.value = []
  deployGitHubDockerfilesTruncated.value = false
  const repo = deploySelectedGitHubRepo.value
  if (gitSourceProvider.value !== 'github' || !deployGitHubAppId.value || !repo) {
    return
  }
  const editVersionAtStart = deployDockerfileEditVersion
  const controller = new AbortController()
  deployGitHubDockerfilesRequest = controller
  deployGitHubDockerfilesLoading.value = true
  try {
    const result = await listGitHubDockerfiles(
      deployGitHubAppId.value,
      repo.installationId,
      repo.fullName,
      refName ?? (gitRef.value || repo.defaultBranch || 'main'),
      controller.signal,
    )
    if (controller.signal.aborted || !active || !deployOpen.value || deploySourceMode.value !== 'git' || gitSourceProvider.value !== 'github') {
      return
    }
    deployGitHubDockerfiles.value = result.dockerfiles
    deployGitHubDockerfilesTruncated.value = result.truncated
    if (editVersionAtStart !== deployDockerfileEditVersion) {
      return
    }
    const first = result.dockerfiles[0]
    if (first) {
      deployCustomDockerfile.value = false
      gitBuildContext.value = first.suggestedBuildContext
      gitDockerfilePath.value = contextRelativeDockerfilePath(first.path, first.suggestedBuildContext)
    } else {
      deployCustomDockerfile.value = true
    }
  } catch {
    if (!controller.signal.aborted && active) {
      deployGitHubDockerfiles.value = []
      deployGitHubDockerfilesTruncated.value = false
    }
  } finally {
    if (deployGitHubDockerfilesRequest === controller) deployGitHubDockerfilesLoading.value = false
  }
}

function onDeployGitHubBranchChanged(branchName: string) {
  gitRef.value = branchName
  deployAutoDeployBranch.value = branchName
  void loadDeployGitHubDockerfiles(branchName)
}

function onDeployDockerfileSelected(value: string) {
  markDeployDockerfileManuallyEdited()
  if (value === CUSTOM_DOCKERFILE_VALUE) {
    deployCustomDockerfile.value = true
    return
  }
  const match = deployGitHubDockerfiles.value.find(item => item.path === value)
  deployCustomDockerfile.value = false
  if (match) {
    gitBuildContext.value = match.suggestedBuildContext
    gitDockerfilePath.value = contextRelativeDockerfilePath(match.path, match.suggestedBuildContext)
  } else {
    gitDockerfilePath.value = value
  }
}

async function loadDeployGitHubBranches() {
  deployGitHubBranchesRequest?.abort()
  deployGitHubDockerfilesRequest?.abort()
  deployGitHubBranches.value = []
  deployGitHubDockerfiles.value = []
  deployGitHubDockerfilesTruncated.value = false
  deployCustomDockerfile.value = false
  const repo = deploySelectedGitHubRepo.value
  if (!deployGitHubAppId.value || !repo) {
    return
  }
  const defaultBranch = repo.defaultBranch || 'main'
  gitRepoUrl.value = repo.cloneUrl
  gitRef.value = defaultBranch
  deployAutoDeployBranch.value = defaultBranch
  const controller = new AbortController()
  deployGitHubBranchesRequest = controller
  deployGitHubBranchesLoading.value = true
  void loadDeployGitHubDockerfiles(defaultBranch)
  try {
    const items = await listGitHubBranches(deployGitHubAppId.value, repo.installationId, repo.fullName, controller.signal)
    if (!controller.signal.aborted && active) deployGitHubBranches.value = items
  } catch {
    if (!controller.signal.aborted && active) deployGitHubBranches.value = []
  } finally {
    if (deployGitHubBranchesRequest === controller) deployGitHubBranchesLoading.value = false
  }
}

function selectGitSourceProvider(provider: 'manual' | 'github') {
  gitSourceProvider.value = provider
  deployError.value = ''
  if (provider === 'github') {
    resumeDeployGitHubSelection()
  } else {
    deployGitHubReposRequest?.abort()
    deployGitHubBranchesRequest?.abort()
    deployGitHubDockerfilesRequest?.abort()
    deployGitHubReposLoading.value = false
    deployGitHubBranchesLoading.value = false
    deployGitHubDockerfilesLoading.value = false
    deployAutoDeployEnabled.value = false
  }
}

async function loadDeployBuilderStatus() {
  deployBuilderRequest?.abort()
  const controller = new AbortController()
  deployBuilderRequest = controller
  try {
    const status = await getBuilderStatus(controller.signal)
    if (!controller.signal.aborted && active) gitBuilderStatus.value = status
  } catch {
    // Informational only; deploy endpoint validates builder availability.
  }
}

const maxDeployBrowserLogChars = 512 * 1024

function isTerminalBuildStatus(status: string) {
  return status !== 'queued' && status !== 'running'
}

async function cancelNewGitBuild(buildId: string) {
  if (cancelingDeployBuild.value) return
  cancelingDeployBuild.value = true
  try {
    const updated = await cancelGitBuild(props.swarmId, buildId)
    if (
      active &&
      deployGitBuild.value?.id === buildId &&
      (!isTerminalBuildStatus(deployGitBuild.value.status) || isTerminalBuildStatus(updated.status))
    ) {
      deployGitBuild.value = updated
    }
  } catch (cause) {
    if (active) deployError.value = message(cause)
  } finally {
    cancelingDeployBuild.value = false
  }
}

function toggleDeployOpen() {
  deployOpen.value = !deployOpen.value
  if (!deployOpen.value) {
    clearDeploySecrets()
    deployGitHubReposRequest?.abort()
    deployGitHubBranchesRequest?.abort()
    deployGitHubDockerfilesRequest?.abort()
    deployGitHubReposLoading.value = false
    deployGitHubBranchesLoading.value = false
    deployGitHubDockerfilesLoading.value = false
    deploySettingsOpen.value = false
    deployStorageOpen.value = false
  } else {
    resumeDeployGitHubSelection()
  }
}

function defaultStorageNodeId() {
  const readyActive = clusterNodes.value.find(
    node => node.readiness.toLowerCase() === 'ready' && node.availability.toLowerCase() === 'active',
  )
  return readyActive?.id ?? clusterNodes.value[0]?.id ?? ''
}

function toggleDeployStorage() {
  deployStorageOpen.value = !deployStorageOpen.value
  if (deployStorageOpen.value && !deployVolumeRows.value.length) {
    addDeployVolumeRow()
  }
}

function addDeployVolumeRow() {
  deployVolumeRows.value.push({ id: nextDeployRowId++, volumeName: '', mountPath: deployVolumeRows.value.length === 0 ? '/data' : '', readOnly: false })
  if (!deployStorageNodeId.value) {
    deployStorageNodeId.value = defaultStorageNodeId()
  }
  const currentReplicas = replicaCount(replicas.value)
  if (currentReplicas !== null && currentReplicas > 1) {
    replicas.value = 1
  }
}

function removeDeployVolumeRow(id: number) {
  deployVolumeRows.value = deployVolumeRows.value.filter(row => row.id !== id)
}

function onDeployVolumeNameChanged(row: DraftDeployVolume) {
  const match = detachedVolumes.value.find(v => v.name === row.volumeName.trim())
  if (match?.storageNodeId && clusterNodes.value.some(n => n.id === match.storageNodeId)) {
    if (!deployStorageNodeId.value || deployVolumeRows.value.length === 1) {
      deployStorageNodeId.value = match.storageNodeId
    }
  }
}

const configuredInitialSettingsLabel = computed(() => {
  const envCount = deployEnvRows.value.filter(row => row.name.trim() || row.value).length
  const secretCount = deploySecretRows.value.filter(row => row.name.trim() || row.target.trim() || row.value).length
  const parts: string[] = []
  if (envCount > 0) parts.push(`${envCount} ${envCount === 1 ? 'var' : 'vars'}`)
  if (secretCount > 0) parts.push(`${secretCount} ${secretCount === 1 ? 'secret' : 'secrets'}`)
  return parts.length ? ` (${parts.join(', ')} configured)` : ''
})

function toggleDeploySettings() {
  deploySettingsOpen.value = !deploySettingsOpen.value
}

document.addEventListener('visibilitychange', onVisibilityChange)
watch([() => props.cluster, () => props.swarmId], () => {
  deployBuildStream?.abort()
  deployBuildStream = undefined
  deployGitBuild.value = null
  clearDeploySecrets()
  void refresh()
}, { immediate: true })
onMounted(() => { void refreshRegistries() })
onBeforeUnmount(() => {
  active = false
  clearTimeout(pollTimer)
  document.removeEventListener('visibilitychange', onVisibilityChange)
  clearCopiedState()
  clearDeploySecrets()
  listRequest?.abort()
  inspectRequest?.abort()
  registriesRequest?.abort()
  volumesRequest?.abort()
  deployBuildStream?.abort()
  deployBuilderRequest?.abort()
  deployGitHubAppsRequest?.abort()
  deployGitHubReposRequest?.abort()
  deployGitHubBranchesRequest?.abort()
  deployGitHubDockerfilesRequest?.abort()
})

function addDeployEnvRow() {
  deployEnvRows.value.push({ id: nextDeployRowId++, name: '', value: '' })
}

function removeDeployEnvRow(id: number) {
  deployEnvRows.value = deployEnvRows.value.filter(row => row.id !== id)
}

function addDeploySecretRow() {
  deploySecretRows.value.push({ id: nextDeployRowId++, name: '', target: '', value: '', multiline: false })
}

function removeDeploySecretRow(id: number) {
  deploySecretRows.value = deploySecretRows.value.filter(row => row.id !== id)
}

async function deploy() {
  if (busy.value) return
  deployError.value = ''
  const count = replicaCount(replicas.value)
  if (deploySourceMode.value === 'git') {
    if (gitSourceProvider.value === 'github') {
      if (count === null || !name.value.trim() || !deployGitHubAppId.value || !deploySelectedGitHubRepo.value) {
        deployError.value = 'Enter an application name, select a GitHub App and repository, and enter a non-negative whole number of replicas.'
        return
      }
    } else if (count === null || !name.value.trim() || !gitRepoUrl.value.trim()) {
      deployError.value = 'Enter an application name, an HTTPS Git repository URL, and a non-negative whole number of replicas.'
      return
    }
    if (!gitTargetRepository.value.trim() && registryCredentialId.value) {
      deployError.value = 'Enter a custom target image repository when selecting an external registry credential, or leave both empty to use the UnHost internal registry.'
      return
    }
  } else if (count === null || !name.value.trim() || !image.value.trim()) {
    deployError.value = 'Enter an application name, an image reference, and a non-negative whole number of replicas.'
    return
  }

  const initialEnv: EnvironmentVariable[] = []
  const seenEnv = new Set<string>()
  for (const row of deployEnvRows.value) {
    const trimmedName = row.name.trim()
    if (!trimmedName && !row.value) continue
    if (!trimmedName) {
      deployError.value = 'Every environment variable needs a name.'
      return
    }
    if (seenEnv.has(trimmedName)) {
      deployError.value = `Duplicate environment variable '${trimmedName}'.`
      return
    }
    seenEnv.add(trimmedName)
    initialEnv.push({ name: trimmedName, value: row.value })
  }

  const initialSecrets: InitialSecret[] = []
  const seenSecretNames = new Set<string>()
  for (const row of deploySecretRows.value) {
    const trimmedName = row.name.trim()
    const trimmedTarget = row.target.trim()
    if (!trimmedName && !trimmedTarget && !row.value) continue
    if (!trimmedName || !row.value) {
      deployError.value = 'Every initial secret needs a name and value.'
      return
    }
    if (seenSecretNames.has(trimmedName)) {
      deployError.value = `Duplicate secret name '${trimmedName}'.`
      return
    }
    seenSecretNames.add(trimmedName)
    initialSecrets.push({
      name: trimmedName,
      value: row.value,
      ...(trimmedTarget ? { target: trimmedTarget } : {}),
    })
  }

  const initialVolumes: VolumeMountInput[] = []
  const seenVolumeNames = new Set<string>()
  const seenMountPaths = new Set<string>()
  for (const row of deployVolumeRows.value) {
    const trimmedName = row.volumeName.trim()
    const trimmedPath = row.mountPath.trim()
    if (!trimmedName && !trimmedPath) continue
    if (!trimmedName || !trimmedPath) {
      deployError.value = 'Every attached volume needs both a named volume and a container mount path.'
      return
    }
    if (seenVolumeNames.has(trimmedName)) {
      deployError.value = `Duplicate volume name '${trimmedName}'.`
      return
    }
    if (seenMountPaths.has(trimmedPath)) {
      deployError.value = `Duplicate mount path '${trimmedPath}'.`
      return
    }
    seenVolumeNames.add(trimmedName)
    seenMountPaths.add(trimmedPath)
    initialVolumes.push({ volumeName: trimmedName, mountPath: trimmedPath, readOnly: row.readOnly })
  }
  if (initialVolumes.length > 0 && !deployStorageNodeId.value) {
    deployError.value = 'Select the Swarm storage node holding the named volume data.'
    return
  }
  if (initialVolumes.some(v => !v.readOnly) && count > 1) {
    deployError.value = 'Writable local named volumes require at most 1 replica.'
    return
  }

  deploying.value = true
  try {
    if (deploySourceMode.value === 'git') {
      const ghRepo = gitSourceProvider.value === 'github' ? deploySelectedGitHubRepo.value : null
      const effectiveRef = gitRef.value.trim() || ghRepo?.defaultBranch || 'main'
      const started = await deployGitApplication(props.swarmId, {
        name: name.value.trim(),
        kind: kind.value,
        replicas: count,
        repositoryUrl: ghRepo ? ghRepo.cloneUrl : gitRepoUrl.value.trim(),
        gitRef: effectiveRef,
        dockerfilePath: gitDockerfilePath.value.trim() || 'Dockerfile',
        buildContext: gitBuildContext.value.trim() || '.',
        targetRepository: gitTargetRepository.value.trim() || null,
        registryCredentialId: gitTargetRepository.value.trim() ? (registryCredentialId.value || null) : null,
        gitUsername: ghRepo ? null : (gitUsername.value.trim() || null),
        gitToken: ghRepo ? null : (gitToken.value || null),
        ...(ghRepo
          ? {
              gitHubAppId: deployGitHubAppId.value,
              gitHubInstallationId: ghRepo.installationId,
              gitHubRepositoryId: ghRepo.id,
              gitHubRepositoryFullName: ghRepo.fullName,
              autoDeployEnabled: deployAutoDeployEnabled.value,
              autoDeployBranch: deployAutoDeployEnabled.value
                ? (deployAutoDeployBranch.value.trim() || effectiveRef)
                : null,
            }
          : {}),
        ...(initialEnv.length ? { environmentVariables: initialEnv } : {}),
        ...(initialSecrets.length ? { secrets: initialSecrets } : {}),
        ...(initialVolumes.length ? { storageNodeId: deployStorageNodeId.value, volumes: initialVolumes } : {}),
      })
      if (!active) return
      deployGitBuild.value = started
      deploying.value = false
      void followNewGitBuild(started.id)
      return
    }

    const id = await deployApplication(props.swarmId, {
      name: name.value.trim(),
      image: image.value.trim(),
      kind: kind.value,
      replicas: count,
      registryCredentialId: registryCredentialId.value || null,
      ...(initialEnv.length ? { environmentVariables: initialEnv } : {}),
      ...(initialSecrets.length ? { secrets: initialSecrets } : {}),
      ...(initialVolumes.length ? { storageNodeId: deployStorageNodeId.value, volumes: initialVolumes } : {}),
    })
    if (!active) return
    name.value = ''
    image.value = ''
    registryCredentialId.value = ''
    replicas.value = 1
    deployEnvRows.value = []
    deployVolumeRows.value = []
    deployStorageNodeId.value = ''
    deployStorageOpen.value = false
    clearDeploySecrets()
    deploySettingsOpen.value = false
    deployOpen.value = false
    await Promise.all([refreshList(), refreshVolumes(), inspect(id)])
    await nextTick()
    document.getElementById('selected-application')?.focus()
  } catch (cause) {
    deployError.value = message(cause)
  } finally {
    deploying.value = false
  }
}

async function followNewGitBuild(buildId: string) {
  deployBuildStream?.abort()
  const controller = new AbortController()
  deployBuildStream = controller
  let delayMs = 1000

  while (active && !controller.signal.aborted) {
    let receivedDone = false
    try {
      await streamGitBuild({ target: props.swarmId, buildId, signal: controller.signal }, (event) => {
        if (!active || controller.signal.aborted) return
        if (event.kind === 'snapshot') {
          deployGitBuild.value = event.build
          delayMs = 1000
        } else if (event.kind === 'log' && deployGitBuild.value) {
          const addition = event.log.text + '\n'
          if (deployGitBuild.value.logs.length + addition.length <= maxDeployBrowserLogChars) {
            deployGitBuild.value = {
              ...deployGitBuild.value,
              logs: deployGitBuild.value.logs + addition,
            }
          } else if (!deployGitBuild.value.logTruncated) {
            deployGitBuild.value = { ...deployGitBuild.value, logTruncated: true }
          }
        } else if (event.kind === 'stage' && deployGitBuild.value) {
          deployGitBuild.value = {
            ...deployGitBuild.value,
            status: event.stage.status,
            currentStage: event.stage.currentStage,
            resolvedCommit: event.stage.resolvedCommit,
            imageDigest: event.stage.imageDigest,
            imageReference: event.stage.imageReference,
            serviceId: event.stage.serviceId,
            failedStage: event.stage.failedStage,
            errorMessage: event.stage.errorMessage,
            startedAt: event.stage.startedAt,
            finishedAt: event.stage.finishedAt,
          }
        } else if (event.kind === 'done') {
          receivedDone = true
          deployGitBuild.value = event.build
          if (event.build.status === 'succeeded') {
            void finishNewGitBuildDeploy(event.build)
          }
        }
      })
    } catch (cause) {
      if (controller.signal.aborted || !active) return
      deployError.value = message(cause)
    }

    if (receivedDone || controller.signal.aborted || !active) return

    try {
      const latest = await getGitBuild(props.swarmId, buildId, controller.signal)
      if (!active || controller.signal.aborted) return
      deployGitBuild.value = latest
      deployError.value = ''
      if (latest.status !== 'queued' && latest.status !== 'running') {
        if (latest.status === 'succeeded') void finishNewGitBuildDeploy(latest)
        return
      }
    } catch (cause) {
      if (controller.signal.aborted || !active) return
      deployError.value = message(cause)
    }

    await new Promise<void>((resolve) => {
      const timer = setTimeout(resolve, delayMs)
      controller.signal.addEventListener('abort', () => {
        clearTimeout(timer)
        resolve()
      }, { once: true })
    })
    delayMs = Math.min(delayMs * 2, 5000)
  }
}

async function finishNewGitBuildDeploy(completed: GitBuild) {
  name.value = ''
  image.value = ''
  gitRepoUrl.value = ''
  gitRef.value = 'main'
  gitDockerfilePath.value = 'Dockerfile'
  gitBuildContext.value = '.'
  gitTargetRepository.value = ''
  gitUsername.value = ''
  registryCredentialId.value = ''
  replicas.value = 1
  deployEnvRows.value = []
  deployVolumeRows.value = []
  deployStorageNodeId.value = ''
  deployStorageOpen.value = false
  clearDeploySecrets()
  deploySettingsOpen.value = false
  deployOpen.value = false
  deployGitBuild.value = null
  if (completed.serviceId) {
    await Promise.all([refreshList(), refreshVolumes(), inspect(completed.serviceId)])
  } else {
    await Promise.all([refreshList(), refreshVolumes()])
  }
  await nextTick()
  document.getElementById('selected-application')?.focus()
}

async function toggleUpdateImage() {
  if (!selected.value) return
  updateOpen.value = !updateOpen.value
  updateError.value = ''
  const attempt = ++updateFormAttempt
  if (updateOpen.value) {
    const openedForId = selected.value.id
    updateImage.value = selected.value.image ?? ''
    updateVersion.value = selected.value.version ?? null
    const linkedId = selected.value.registryCredentialId ?? ''
    updateRegistryId.value = linkedId
    if (!registries.value.length || registriesError.value || (linkedId && !registries.value.some(r => r.id === linkedId))) {
      await refreshRegistries()
    }
    if (
      active &&
      attempt === updateFormAttempt &&
      updateOpen.value &&
      selected.value?.id === openedForId &&
      updateRegistryId.value === linkedId &&
      linkedId &&
      !registriesError.value &&
      !registries.value.some(r => r.id === linkedId)
    ) {
      updateRegistryId.value = ''
    }
  } else {
    updateVersion.value = null
  }
}

async function submitImageUpdate() {
  const application = selected.value
  if (!application?.managed || busy.value || inspecting.value) return
  updateError.value = ''
  const nextImage = updateImage.value.trim()
  if (!nextImage) {
    updateError.value = 'Enter an image reference.'
    return
  }
  const version = updateVersion.value ?? application.version
  if (version === null || version === undefined) {
    updateError.value = 'Refresh the application before updating its image.'
    return
  }
  updating.value = true
  try {
    await updateApplicationImage(
      props.swarmId,
      application.id,
      version,
      nextImage,
      updateRegistryId.value || null,
    )
    if (!active) return
    updateOpen.value = false
    updateVersion.value = null
    await refresh()
  } catch (cause) {
    if (active) updateError.value = message(cause)
  } finally {
    updating.value = false
  }
}

async function mutate(action: 'scale' | 'restart' | 'remove') {
  const application = selected.value
  if (!application?.managed || busy.value || inspecting.value) return
  if (action === 'remove' ? !confirming.value : !hasLiveService.value) return
  const id = application.id
  pending.value = true
  actionError.value = ''
  actionConflict.value = false
  try {
    if (action === 'scale') {
      const count = replicaCount(desired.value)
      if (count === null) throw new Error('Enter a non-negative whole number of replicas.')
      await scaleApplication(props.swarmId, id, count)
    } else if (action === 'restart') {
      const key = pendingRestarts.get(id) ?? Array.from(
        crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0'),
      ).join('')
      pendingRestarts.set(id, key)
      await restartApplication(props.swarmId, id, key)
      pendingRestarts.delete(id)
      retryingRestart.value = false
    } else {
      await removeApplication(props.swarmId, id)
      pendingRestarts.delete(id)
      clearSelection()
    }
    if (active) await refresh()
    if (active && action === 'remove') {
      await nextTick()
      const destination = document.getElementById('selected-application') ??
        document.querySelector<HTMLElement>('[aria-controls="deploy-application"]')
      destination?.focus()
    }
  } catch (cause) {
    const isConflict = cause instanceof ApplicationRequestError && cause.status === 409
    actionConflict.value = isConflict
    if (action === 'restart') {
      const definitiveNonRetryable = cause instanceof ApplicationRequestError && (
        cause.status === 422 ||
        cause.status === 400 ||
        cause.status === 403 ||
        cause.status === 404
      )
      if (definitiveNonRetryable) {
        pendingRestarts.delete(id)
        retryingRestart.value = false
      } else {
        retryingRestart.value = true
      }
    }
    actionError.value = message(cause)
  } finally {
    pending.value = false
  }
}

async function copyDigest(digest: string) {
  clearCopiedState()
  const attempt = copyAttempt
  let status = 'Digest copied.'
  try {
    await copyText(digest)
  } catch {
    status = 'Could not copy the digest. Select and copy it manually.'
  }
  if (copyAttempt !== attempt) return
  copyStatus.value = status
  copyTimer = setTimeout(clearCopiedState, 2000)
}

function openRemoveConfirmation() {
  confirming.value = true
  void nextTick(() => document.getElementById('cancel-remove')?.focus())
}

function cancelRemoveConfirmation() {
  confirming.value = false
  void nextTick(() => document.getElementById('remove-application')?.focus())
}

function statusColor(status: string | null) {
  if (status === 'ready' || status === 'completed') return 'text-emerald-400'
  if (status === 'degraded' || status?.includes('paused')) return 'text-red-300'
  if (status) return 'text-amber-300'
  return 'text-muted-foreground'
}
</script>

<template>
  <section aria-labelledby="applications-heading" class="space-y-5">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <h2 id="applications-heading" class="text-3xl font-semibold tracking-tight">Applications</h2>
      <div class="flex flex-wrap items-center gap-2">
        <Button variant="outline" :disabled="loading || inspecting || busy" @click="refresh()">
          <RefreshCw aria-hidden="true" /> Refresh applications
        </Button>
        <Button aria-controls="deploy-application" :aria-expanded="deployOpen"
          :disabled="deploying" @click="toggleDeployOpen">
          <Plus v-if="!deployOpen" aria-hidden="true" /> {{ deployOpen ? 'Cancel' : 'Deploy application' }}
        </Button>
      </div>
    </div>

    <div v-show="deployOpen" id="deploy-application" class="space-y-4 rounded-xl border border-border bg-card p-5">
      <div class="flex flex-wrap items-center justify-between gap-3 border-b border-border pb-3">
        <div role="tablist" aria-label="Deployment source" class="flex w-fit rounded-lg border border-input bg-muted p-0.5">
          <button
            type="button"
            role="tab"
            :aria-selected="deploySourceMode === 'image'"
            :disabled="busy"
            class="h-7 rounded-md px-3 text-sm text-muted-foreground hover:text-foreground focus-visible:ring-3 focus-visible:ring-ring/50 aria-selected:bg-card aria-selected:text-foreground disabled:opacity-60"
            @click="selectDeploySourceMode('image')"
          >
            Container image
          </button>
          <button
            type="button"
            role="tab"
            :aria-selected="deploySourceMode === 'git'"
            :disabled="busy"
            class="h-7 rounded-md px-3 text-sm text-muted-foreground hover:text-foreground focus-visible:ring-3 focus-visible:ring-ring/50 aria-selected:bg-card aria-selected:text-foreground disabled:opacity-60"
            @click="selectDeploySourceMode('git')"
          >
            Git repository
          </button>
        </div>
        <span
          v-if="deploySourceMode === 'git' && gitBuilderStatus"
          class="rounded-full border px-2.5 py-0.5 text-xs"
          :class="gitBuilderStatus.reachable ? 'border-emerald-500/30 text-emerald-300' : 'border-amber-500/30 text-amber-300'"
        >
          {{ gitBuilderStatus.reachable
            ? (gitBuilderStatus.mode === 'dedicated-docker' ? 'Dedicated builder ready' : 'Local builder ready')
            : (gitBuilderStatus.configured ? 'Builder unreachable' : 'Builder disabled') }}
        </span>
      </div>
      <form aria-label="Deploy application" class="space-y-4" @submit.prevent="deploy">
        <div
          class="grid gap-4 sm:grid-cols-2"
          :class="deploySourceMode === 'git'
            ? 'lg:grid-cols-[1fr_10rem_7rem]'
            : 'lg:grid-cols-[1fr_2fr_10rem_7rem]'"
        >
          <div class="space-y-2">
            <Label for="application-name">Name</Label>
            <Input id="application-name" v-model="name" placeholder="my-app" required :disabled="busy" />
          </div>
          <div v-if="deploySourceMode === 'image'" class="space-y-2">
            <Label for="application-image">Image reference</Label>
            <Input id="application-image" v-model="image" class="font-mono" placeholder="nginx:stable or ghcr.io/org/app:1.0"
              required :disabled="busy" />
          </div>
          <div class="space-y-2">
            <span id="application-kind" class="block text-sm font-medium">Kind</span>
            <div role="group" aria-labelledby="application-kind"
              class="flex w-fit rounded-lg border border-input bg-muted p-0.5">
              <button v-for="option in kinds" :key="option" type="button"
                :aria-pressed="kind === option" :disabled="busy"
                class="h-7 rounded-md px-3 text-sm capitalize text-muted-foreground hover:text-foreground focus-visible:ring-3 focus-visible:ring-ring/50 aria-pressed:bg-card aria-pressed:text-foreground disabled:opacity-60"
                @click="kind = option">{{ option }}</button>
            </div>
          </div>
          <div class="space-y-2">
            <Label for="application-replicas">Replicas</Label>
            <Input id="application-replicas" v-model="replicas" type="number" min="0" :max="deployHasWritableVolume ? 1 : undefined" step="1" required
              class="tabular-nums" :disabled="busy" />
          </div>
        </div>
        <div v-if="deploySourceMode === 'git'" class="space-y-4 rounded-lg border border-border bg-muted/20 p-4">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div role="tablist" aria-label="Git provider" class="flex w-fit rounded-lg border border-input bg-muted p-0.5">
              <button
                type="button"
                role="tab"
                :aria-selected="gitSourceProvider === 'github'"
                :disabled="busy"
                class="h-7 rounded-md px-3 text-xs text-muted-foreground hover:text-foreground aria-selected:bg-card aria-selected:text-foreground"
                @click="selectGitSourceProvider('github')"
              >
                GitHub App
              </button>
              <button
                type="button"
                role="tab"
                :aria-selected="gitSourceProvider === 'manual'"
                :disabled="busy"
                class="h-7 rounded-md px-3 text-xs text-muted-foreground hover:text-foreground aria-selected:bg-card aria-selected:text-foreground"
                @click="selectGitSourceProvider('manual')"
              >
                HTTPS URL
              </button>
            </div>
            <RouterLink :to="{ name: 'github' }" class="text-xs text-muted-foreground underline hover:text-foreground">
              Manage GitHub Apps
            </RouterLink>
          </div>
          <div v-if="gitSourceProvider === 'manual'" class="space-y-1.5">
            <Label for="application-git-url">HTTPS Git repository URL</Label>
            <Input
              id="application-git-url"
              v-model="gitRepoUrl"
              class="font-mono"
              placeholder="https://github.com/org/repo.git"
              required
              :disabled="busy"
            />
          </div>
          <div v-if="gitSourceProvider === 'github'" class="grid gap-4 sm:grid-cols-2">
            <div class="space-y-1.5">
              <Label for="application-github-app">Connected GitHub account</Label>
              <Select
                id="application-github-app"
                v-model="deployGitHubAppId"
                :options="deployGitHubAppOptions"
                :placeholder="deployGitHubAppsLoading ? 'Loading GitHub accounts…' : 'Select a GitHub account…'"
                :disabled="busy || deployGitHubAppsLoading"
                @change="loadDeployGitHubRepos()"
              />
              <p v-if="deployGitHubAppsError" role="alert" class="text-xs text-red-300">{{ deployGitHubAppsError }}</p>
              <p v-else-if="!deployGitHubAppsLoading && !deployGitHubApps.length" class="text-xs text-muted-foreground">
                No GitHub accounts connected yet. Connect one on the <RouterLink :to="{ name: 'github' }" class="underline">GitHub</RouterLink> page first.
              </p>
            </div>
            <div class="space-y-1.5">
              <Label for="application-github-repo">GitHub repository</Label>
              <Select
                id="application-github-repo"
                v-model="deployGitHubRepoKey"
                :options="deployGitHubRepoOptions"
                :placeholder="deployGitHubReposLoading ? 'Loading repositories…' : 'Select a repository…'"
                :disabled="busy || !deployGitHubAppId || deployGitHubReposLoading"
                @change="loadDeployGitHubBranches()"
              />
              <p v-if="deployGitHubReposError" role="alert" class="text-xs text-red-300">{{ deployGitHubReposError }}</p>
            </div>
          </div>
          <div class="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
            <div class="space-y-2">
              <Label for="application-git-ref">Branch, tag, or commit</Label>
              <Select
                v-if="gitSourceProvider === 'github' && deployGitHubBranches.length"
                id="application-git-ref"
                :model-value="gitRef"
                :options="deployGitHubBranchOptions"
                :placeholder="deployGitHubBranchesLoading ? 'Loading branches…' : 'Select a branch…'"
                :disabled="busy || deployGitHubBranchesLoading"
                class="font-mono text-xs"
                @change="onDeployGitHubBranchChanged"
              />
              <Input v-else id="application-git-ref" v-model="gitRef" class="font-mono text-xs" placeholder="main" required :disabled="busy" />
            </div>
            <div class="space-y-2">
              <Label
                :for="gitSourceProvider === 'github' && deployGitHubDockerfiles.length && !deployCustomDockerfile
                  ? 'application-git-dockerfile-select'
                  : 'application-git-dockerfile'"
              >
                Dockerfile path
              </Label>
              <Select
                v-if="gitSourceProvider === 'github' && deployGitHubDockerfiles.length"
                id="application-git-dockerfile-select"
                aria-label="Dockerfile path"
                :model-value="deployDockerfileSelectValue"
                :options="deployDockerfileOptions"
                :placeholder="deployGitHubDockerfilesLoading ? 'Scanning repository…' : 'Select a Dockerfile…'"
                :disabled="busy || deployGitHubDockerfilesLoading"
                class="font-mono text-xs"
                @change="onDeployDockerfileSelected"
              />
              <Input
                v-if="gitSourceProvider !== 'github' || !deployGitHubDockerfiles.length || deployCustomDockerfile"
                id="application-git-dockerfile"
                v-model="gitDockerfilePath"
                class="font-mono text-xs"
                :placeholder="deployGitHubDockerfilesLoading ? 'Scanning for Dockerfiles…' : 'Dockerfile'"
                :disabled="busy"
                @input="markDeployDockerfileManuallyEdited()"
              />
              <p v-if="gitSourceProvider === 'github' && deployGitHubDockerfilesTruncated" class="text-[11px] text-muted-foreground">
                Large repository tree was truncated; pick Custom path… if your Dockerfile is not listed.
              </p>
            </div>
            <div class="space-y-2">
              <Label for="application-git-context">Build context</Label>
              <Input
                id="application-git-context"
                v-model="gitBuildContext"
                class="font-mono text-xs"
                placeholder="."
                :disabled="busy"
                @input="markDeployDockerfileManuallyEdited()"
              />
            </div>
          </div>
          <details class="rounded-md border border-border bg-background/40 p-3">
            <summary class="cursor-pointer text-xs font-medium text-muted-foreground hover:text-foreground">
              Container registry override (optional — defaults to UnHost internal registry)
            </summary>
            <div class="mt-3 grid gap-4 sm:grid-cols-2">
              <div class="space-y-2">
                <Label for="application-git-target">Target image repository (optional)</Label>
                <Input id="application-git-target" v-model="gitTargetRepository" class="font-mono text-xs" placeholder="Leave blank for UnHost internal registry (e.g. ghcr.io/org/my-app)" :disabled="busy" />
                <p class="text-[11px] text-muted-foreground">
                  Leave empty to push to the UnHost-managed internal registry automatically. Enter a custom path to push to GHCR, Docker Hub, or a private registry.
                </p>
              </div>
              <div class="space-y-2">
                <div class="flex items-center justify-between gap-2">
                  <Label for="application-registry">Container registry credential (optional)</Label>
                  <RouterLink :to="{ name: 'registries' }" class="text-xs text-muted-foreground underline hover:text-foreground">
                    Manage registries
                  </RouterLink>
                </div>
                <Select
                  id="application-registry"
                  v-model="registryCredentialId"
                  :options="registryOptions"
                  placeholder="Automatic (UnHost internal) / Public"
                  :disabled="busy"
                />
                <p class="text-[11px] text-muted-foreground">
                  Only needed when pushing to a private external target image repository.
                </p>
              </div>
            </div>
            <p v-if="registriesError" role="alert" class="mt-2 flex items-center gap-2 text-xs text-red-300">
              <span>Could not load saved registries: {{ registriesError }}</span>
              <button type="button" class="underline hover:text-foreground" @click="refreshRegistries">Retry</button>
            </p>
          </details>
          <div v-if="gitSourceProvider === 'github'" class="space-y-2 rounded-md border border-border bg-background/40 p-3">
            <label class="flex items-center gap-2 text-xs font-medium">
              <input v-model="deployAutoDeployEnabled" type="checkbox" :disabled="busy" />
              Automatically build &amp; deploy on verified GitHub push webhooks
            </label>
            <div v-if="deployAutoDeployEnabled" class="space-y-1 pt-1 sm:max-w-xs">
              <Label for="application-autodeploy-branch" class="text-xs">Watched branch</Label>
              <Select
                v-if="deployGitHubBranches.length"
                id="application-autodeploy-branch"
                v-model="deployAutoDeployBranch"
                :options="deployGitHubBranchOptions"
                placeholder="Select watched branch…"
                :disabled="busy"
                class="h-8 font-mono text-xs"
              />
              <Input
                v-else
                id="application-autodeploy-branch"
                v-model="deployAutoDeployBranch"
                class="font-mono text-xs"
                placeholder="main"
                required
                :disabled="busy"
              />
            </div>
          </div>
          <div v-else class="grid gap-4 border-t border-border pt-3 sm:grid-cols-2">
            <div class="space-y-1.5">
              <Label for="application-git-username" class="text-xs">Private repository username (optional)</Label>
              <Input id="application-git-username" v-model="gitUsername" autocomplete="username" class="text-xs" placeholder="x-access-token or username" :disabled="busy" />
            </div>
            <div class="space-y-1.5">
              <Label for="application-git-token" class="text-xs">Private repository access token (optional)</Label>
              <Input id="application-git-token" v-model="gitToken" type="password" autocomplete="new-password" class="text-xs" placeholder="Personal access token" :disabled="busy" />
            </div>
          </div>
          <p class="text-xs text-muted-foreground">
            Builds on the configured builder, pushes to the UnHost internal registry (or your custom target repository), and deploys the immutable digest across your Swarm.
          </p>
        </div>
        <div v-if="deploySourceMode !== 'git'" class="grid gap-2 sm:max-w-md">
          <div class="flex items-center justify-between gap-2">
            <Label for="application-registry">Registry credential</Label>
            <RouterLink :to="{ name: 'registries' }" class="text-xs text-muted-foreground underline hover:text-foreground">
              Manage registries
            </RouterLink>
          </div>
          <Select
            id="application-registry"
            v-model="registryCredentialId"
            :options="registryOptions"
            placeholder="Public (no credential)"
            :disabled="busy"
          />
          <p v-if="registriesError" role="alert" class="flex items-center gap-2 text-xs text-red-300">
            <span>Could not load saved registries: {{ registriesError }}</span>
            <button type="button" class="underline hover:text-foreground" @click="refreshRegistries">Retry</button>
          </p>
        </div>
        <div class="space-y-3 border-t border-border pt-3">
          <button type="button" :aria-expanded="deployStorageOpen" :disabled="busy"
            class="text-sm font-medium text-muted-foreground underline hover:text-foreground"
            @click="toggleDeployStorage">
            {{ deployStorageOpen ? 'Hide local storage volumes' : `Attach local storage volumes${configuredInitialStorageLabel || ' (optional)'}` }}
          </button>
          <div v-if="deployStorageOpen" class="space-y-4 rounded-lg border border-border bg-muted/20 p-4">
            <div class="space-y-1.5 sm:max-w-md">
              <Label for="deploy-storage-node" class="text-xs">Storage node (hard placement constraint)</Label>
              <Select
                id="deploy-storage-node"
                v-model="deployStorageNodeId"
                :options="storageNodeOptions"
                placeholder="Select a Swarm node…"
                :disabled="busy"
              />
              <p class="text-xs text-muted-foreground">
                Pins the application to this node so Swarm never starts it with an empty replacement volume elsewhere.
              </p>
            </div>
            <div class="space-y-2">
              <div class="flex items-center justify-between gap-2">
                <span class="text-xs font-medium">Named volumes</span>
                <Button type="button" variant="outline" size="sm" :disabled="busy" @click="addDeployVolumeRow">
                  <Plus aria-hidden="true" /> Add volume
                </Button>
              </div>
              <datalist id="deploy-existing-volumes">
                <option v-for="vol in detachedVolumes" :key="vol.name" :value="vol.name">
                  {{ vol.storageNodeHostname ? `${vol.name} (${vol.storageNodeHostname})` : vol.name }}
                </option>
              </datalist>
              <div
                v-for="(row, index) in deployVolumeRows"
                :key="row.id"
                class="grid gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,1fr)_auto_auto] sm:items-end"
              >
                <div class="space-y-1">
                  <Label :for="`deploy-vol-name-${row.id}`" class="text-xs">Named volume</Label>
                  <Input
                    :id="`deploy-vol-name-${row.id}`"
                    v-model="row.volumeName"
                    list="deploy-existing-volumes"
                    class="font-mono text-xs"
                    placeholder="app-data"
                    :disabled="busy"
                    @change="onDeployVolumeNameChanged(row)"
                  />
                </div>
                <div class="space-y-1">
                  <Label :for="`deploy-vol-path-${row.id}`" class="text-xs">Mount path</Label>
                  <Input
                    :id="`deploy-vol-path-${row.id}`"
                    v-model="row.mountPath"
                    class="font-mono text-xs"
                    placeholder="/data"
                    :disabled="busy"
                  />
                </div>
                <label class="flex h-9 items-center gap-1.5 text-xs text-muted-foreground">
                  <input v-model="row.readOnly" type="checkbox" :disabled="busy" class="rounded border-input" />
                  Read-only
                </label>
                <Button
                  type="button"
                  variant="ghost"
                  size="icon-sm"
                  :aria-label="`Remove initial volume ${row.volumeName || index + 1}`"
                  :disabled="busy"
                  @click="removeDeployVolumeRow(row.id)"
                >
                  <Trash2 aria-hidden="true" />
                </Button>
              </div>
              <p v-if="deployHasWritableVolume" class="text-xs text-muted-foreground">
                Apps with writable local volumes run at most 1 replica and stop the old task before starting a replacement.
              </p>
            </div>
          </div>
        </div>
        <div class="space-y-3 border-t border-border pt-3">
          <button type="button" :aria-expanded="deploySettingsOpen" :disabled="busy"
            class="text-sm font-medium text-muted-foreground underline hover:text-foreground"
            @click="toggleDeploySettings">
            {{ deploySettingsOpen ? 'Hide initial environment variables & secrets' : `Add initial environment variables or secrets${configuredInitialSettingsLabel || ' (optional)'}` }}
          </button>
          <div v-if="deploySettingsOpen" class="space-y-4 rounded-lg border border-border bg-muted/20 p-4">
            <div class="space-y-2">
              <div class="flex items-center justify-between gap-2">
                <span class="text-xs font-medium">Environment variables</span>
                <Button type="button" variant="outline" size="sm" :disabled="busy" @click="addDeployEnvRow">
                  <Plus aria-hidden="true" /> Add variable
                </Button>
              </div>
              <div v-for="(row, index) in deployEnvRows" :key="row.id" class="grid gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,1.5fr)_auto] sm:items-end">
                <div class="space-y-1">
                  <Label :for="`deploy-env-name-${row.id}`" class="text-xs">Name</Label>
                  <Input :id="`deploy-env-name-${row.id}`" v-model="row.name" class="font-mono text-xs" placeholder="LOG_LEVEL" :disabled="busy" />
                </div>
                <div class="space-y-1">
                  <Label :for="`deploy-env-value-${row.id}`" class="text-xs">Value</Label>
                  <Input :id="`deploy-env-value-${row.id}`" v-model="row.value" class="font-mono text-xs" placeholder="info" :disabled="busy" />
                </div>
                <Button type="button" variant="ghost" size="icon-sm" :aria-label="`Remove initial variable ${row.name || index + 1}`"
                  :disabled="busy" @click="removeDeployEnvRow(row.id)">
                  <Trash2 aria-hidden="true" />
                </Button>
              </div>
            </div>
            <div class="space-y-2 border-t border-border pt-3">
              <div class="flex items-center justify-between gap-2">
                <div>
                  <span class="text-xs font-medium">Secrets (mounted at /run/secrets/&lt;target&gt;)</span>
                  <p class="text-xs text-muted-foreground">Write-only Swarm secrets delivered as files. Never shown again.</p>
                </div>
                <Button type="button" variant="outline" size="sm" :disabled="busy" @click="addDeploySecretRow">
                  <Plus aria-hidden="true" /> Add secret
                </Button>
              </div>
              <div v-for="(row, index) in deploySecretRows" :key="row.id" class="space-y-2 rounded-md border border-border/70 bg-background/40 p-3">
                <div class="grid gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,1fr)_auto] sm:items-end">
                  <div class="space-y-1">
                    <Label :for="`deploy-secret-name-${row.id}`" class="text-xs">Secret name</Label>
                    <Input :id="`deploy-secret-name-${row.id}`" v-model="row.name" class="font-mono text-xs" placeholder="db_password" :disabled="busy" />
                  </div>
                  <div class="space-y-1">
                    <Label :for="`deploy-secret-target-${row.id}`" class="text-xs">Target filename</Label>
                    <Input :id="`deploy-secret-target-${row.id}`" v-model="row.target" class="font-mono text-xs" :placeholder="row.name.trim() || 'db_password'" :disabled="busy" />
                  </div>
                  <Button type="button" variant="ghost" size="icon-sm" :aria-label="`Remove initial secret ${row.name || index + 1}`"
                    :disabled="busy" @click="removeDeploySecretRow(row.id)">
                    <Trash2 aria-hidden="true" />
                  </Button>
                </div>
                <div class="space-y-1">
                  <div class="flex items-center justify-between gap-2">
                    <Label :for="`deploy-secret-value-${row.id}`" class="text-xs">Value</Label>
                    <button type="button" class="text-xs text-muted-foreground underline hover:text-foreground" :disabled="busy"
                      @click="row.multiline = !row.multiline">
                      {{ row.multiline ? 'Use single-line masked input' : 'Use multiline input (PEM / JSON)' }}
                    </button>
                  </div>
                  <textarea v-if="row.multiline" :id="`deploy-secret-value-${row.id}`" v-model="row.value" rows="3"
                    autocomplete="off" spellcheck="false" :disabled="busy"
                    class="w-full rounded-md border border-input bg-background px-3 py-2 font-mono text-xs text-foreground shadow-xs outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50 disabled:opacity-60"
                    placeholder="Paste multiline secret value" />
                  <Input v-else :id="`deploy-secret-value-${row.id}`" v-model="row.value" type="password" autocomplete="new-password" class="text-xs" placeholder="Enter secret value" :disabled="busy" />
                </div>
              </div>
            </div>
          </div>
        </div>
        <p v-if="deployError" role="alert" class="text-sm text-red-300">{{ deployError }}</p>
        <Button type="submit" :disabled="busy || (deploySourceMode === 'git' && (gitBuilderStatus?.configured === false || (gitSourceProvider === 'github' && deployGitHubDockerfilesLoading)))">
          {{ deploySourceMode === 'git'
            ? (deploying ? 'Starting build…' : isDeployGitRunning ? 'Building & deploying…' : (gitSourceProvider === 'github' && deployGitHubDockerfilesLoading ? 'Scanning Dockerfiles…' : 'Build & deploy from Git'))
            : (deploying ? 'Deploying…' : 'Deploy application') }}
        </Button>
      </form>
      <GitBuildProgress
        v-if="deploySourceMode === 'git' && deployGitBuild"
        :build="deployGitBuild"
        :existing-application="false"
        :canceling="cancelingDeployBuild"
        @cancel="cancelNewGitBuild"
      />
    </div>

    <p v-if="listError" role="alert" class="text-sm text-red-300">{{ listError }}</p>
    <p v-if="loading && !applications.length" role="status" class="text-sm text-muted-foreground">Loading applications…</p>
    <p v-else-if="!applications.length && !listError" class="text-sm text-muted-foreground">No applications or external services in this Swarm cluster.</p>

    <div class="grid items-start gap-5 lg:grid-cols-[clamp(18rem,25vw,28rem)_minmax(0,1fr)]">
      <div v-if="applications.length" class="min-w-0 space-y-4">
        <section v-if="managedApplications.length" aria-labelledby="managed-applications-heading" class="space-y-2">
          <div class="flex items-center justify-between px-1">
            <h3 id="managed-applications-heading" class="text-xs font-medium tracking-wide text-muted-foreground uppercase">
              UnHost applications
            </h3>
            <span class="text-xs text-muted-foreground tabular-nums">{{ managedApplications.length }}</span>
          </div>
          <ul aria-label="UnHost applications"
            class="min-w-0 divide-y divide-border overflow-hidden rounded-xl border border-border bg-card">
            <li v-for="application in managedApplications" :key="application.id">
              <button type="button" :aria-pressed="selectedId === application.id" :disabled="busy"
                class="grid w-full grid-cols-[minmax(0,1fr)_auto] items-center gap-x-3 gap-y-1 border-l-2 border-transparent aria-pressed:border-foreground px-4 py-4 text-left text-sm hover:bg-muted focus-visible:outline-2 focus-visible:-outline-offset-2 aria-pressed:bg-muted disabled:opacity-60"
                @click="inspect(application.id)">
                <span class="truncate font-medium">{{ application.name }}</span>
                <span class="tabular-nums">{{ application.runningReplicas ?? '—' }} / {{ application.desiredReplicas ?? '—' }}</span>
                <span class="text-xs text-muted-foreground">
                  {{ application.kind === 'worker' ? 'Worker application' : 'Web application' }}
                </span>
                <span class="text-right text-xs capitalize" :class="statusColor(application.rolloutStatus)">
                  {{ application.rolloutStatus?.replaceAll('_', ' ') }}
                </span>
              </button>
            </li>
          </ul>
        </section>

        <section v-if="externalServices.length" aria-labelledby="external-services-heading" class="space-y-2">
          <div class="flex items-center justify-between px-1">
            <h3 id="external-services-heading" class="text-xs font-medium tracking-wide text-muted-foreground uppercase">
              External Swarm services
            </h3>
            <span class="text-xs text-muted-foreground tabular-nums">{{ externalServices.length }}</span>
          </div>
          <ul aria-label="External Swarm services"
            class="min-w-0 divide-y divide-border overflow-hidden rounded-xl border border-border bg-card">
            <li v-for="service in externalServices" :key="service.id">
              <button type="button" :aria-pressed="selectedId === service.id" :disabled="busy"
                class="grid w-full grid-cols-[minmax(0,1fr)_auto] items-center gap-x-3 gap-y-1 border-l-2 border-transparent aria-pressed:border-foreground px-4 py-4 text-left text-sm hover:bg-muted focus-visible:outline-2 focus-visible:-outline-offset-2 aria-pressed:bg-muted disabled:opacity-60"
                @click="inspect(service.id)">
                <span class="truncate font-medium">{{ service.name }}</span>
                <span class="tabular-nums">
                  <template v-if="service.serviceMode === 'replicated-job' || service.serviceMode === 'global-job'">
                    {{ service.completedTasks ?? 0 }} / {{ service.desiredReplicas ?? '—' }}
                  </template>
                  <template v-else>
                    {{ service.runningReplicas ?? '—' }} / {{ service.desiredReplicas ?? '—' }}
                  </template>
                </span>
                <span class="truncate text-xs text-muted-foreground">
                  External{{ service.serviceMode ? ` · ${serviceModeLabel(service.serviceMode)}` : '' }}{{ service.stackName ? ` · ${service.stackName}` : '' }}
                </span>
                <span class="text-right text-xs capitalize" :class="statusColor(service.rolloutStatus)">
                  {{ service.rolloutStatus?.replaceAll('_', ' ') }}
                </span>
              </button>
            </li>
          </ul>
        </section>
      </div>

      <div v-if="selectedId" class="min-w-0 space-y-4 lg:col-start-2">
        <div v-if="inspectError" class="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-border bg-card p-4">
          <p role="alert" class="text-sm text-red-300">{{ inspectError }}</p>
          <Button v-if="inspectMissing" variant="ghost" @click="clearSelection">Dismiss</Button>
        </div>
        <p v-if="inspecting && !selected" role="status" class="text-sm text-muted-foreground">Inspecting application…</p>
        <article v-if="selected" aria-labelledby="selected-application" class="min-w-0 space-y-5 rounded-xl border border-border bg-card p-5">
          <header class="flex flex-wrap items-start justify-between gap-3">
            <div class="min-w-0 space-y-1">
              <div class="flex flex-wrap items-center gap-2">
                <h3 id="selected-application" tabindex="-1" class="break-all text-lg font-semibold outline-none focus-visible:ring-2 focus-visible:ring-ring/50">{{ selected.name }}</h3>
                <span
                  v-if="!selected.managed"
                  class="rounded-full border border-border bg-muted px-2.5 py-0.5 text-xs font-medium text-muted-foreground"
                >
                  External Swarm service · Read-only
                </span>
              </div>
              <p class="text-sm text-muted-foreground">
                <template v-if="selected.managed">
                  {{ selected.kind === 'worker' ? 'Worker application' : 'Web application' }}
                </template>
                <template v-else>
                  Managed outside UnHost{{ selected.serviceMode ? ` · ${serviceModeLabel(selected.serviceMode)}` : '' }}{{ selected.stackName ? ` · Stack ${selected.stackName}` : '' }}
                </template>
              </p>
            </div>
            <div class="text-sm">
              <p class="capitalize" :class="statusColor(selected.rolloutStatus)">{{ selected.rolloutStatus?.replaceAll('_', ' ') ?? 'Unknown status' }}</p>
              <p v-if="isSelectedJob" class="text-muted-foreground">
                <span class="tabular-nums">{{ selected.completedTasks ?? 0 }} / {{ selected.desiredReplicas ?? '—' }}</span> completed
                <span v-if="selected.runningReplicas" class="tabular-nums"> · {{ selected.runningReplicas }} running</span>
              </p>
              <p v-else class="text-muted-foreground">
                <span class="tabular-nums">{{ selected.runningReplicas ?? '—' }} / {{ selected.desiredReplicas ?? '—' }}</span>
                {{ !selected.managed && selected.serviceMode === 'global' ? 'tasks running' : 'replicas running' }}
              </p>
            </div>
          </header>

          <dl class="grid gap-4 border-t pt-4 text-sm xl:grid-cols-2">
            <div class="min-w-0">
              <dt class="text-muted-foreground">Image</dt>
              <dd class="truncate font-mono text-xs" :title="selected.image ?? undefined">{{ selected.image?.split('@')[0] ?? 'Unavailable' }}</dd>
            </div>
            <div v-if="selected.digest" class="min-w-0">
              <dt class="text-muted-foreground">Pinned digest</dt>
              <dd class="flex min-w-0 items-center gap-2">
                <code class="min-w-0 truncate text-xs" :title="selected.digest">{{ selected.digest }}</code>
                <Button variant="ghost" size="icon-sm" aria-label="Copy digest" title="Copy digest"
                  class="shrink-0" @click="copyDigest(selected.digest)">
                  <Check v-if="copyStatus === 'Digest copied.'" aria-hidden="true" />
                  <Copy v-else aria-hidden="true" />
                </Button>
              </dd>
              <dd v-if="copyStatus" role="status" class="text-xs text-muted-foreground">{{ copyStatus }}</dd>
            </div>
            <div v-if="selectedRegistry" class="min-w-0">
              <dt class="text-muted-foreground">Registry credential</dt>
              <dd class="truncate text-xs">{{ selectedRegistry.name }} (<span class="font-mono">{{ selectedRegistry.serverAddress }}</span>)</dd>
            </div>
            <div v-if="!selected.managed && selected.serviceMode" class="min-w-0">
              <dt class="text-muted-foreground">Service mode</dt>
              <dd class="text-xs">{{ serviceModeLabel(selected.serviceMode) }}</dd>
            </div>
            <div v-if="!selected.managed && selected.version !== null && selected.version !== undefined" class="min-w-0">
              <dt class="text-muted-foreground">Swarm version</dt>
              <dd class="font-mono text-xs tabular-nums">#{{ selected.version }}</dd>
            </div>
            <div v-if="!selected.managed && selected.logDriver" class="min-w-0">
              <dt class="text-muted-foreground">Logging driver</dt>
              <dd class="font-mono text-xs">{{ selected.logDriver }}</dd>
            </div>
          </dl>
          <p v-if="selected.rolloutMessage" class="text-sm break-words text-muted-foreground">{{ selected.rolloutMessage }}</p>

          <section v-if="selected.taskErrors?.length" aria-labelledby="task-errors-heading">
            <h4 id="task-errors-heading" class="text-sm font-medium text-red-300">Task errors</h4>
            <ul class="mt-2 space-y-2 text-sm">
              <li v-for="task in selected.taskErrors" :key="task.taskId" class="border-l border-border pl-3 break-words">
                <p class="capitalize text-muted-foreground">{{ task.state ?? 'Task' }} <code class="text-xs normal-case">{{ task.taskId }}</code></p>
                <p v-if="task.message">{{ task.message }}</p>
                <p v-if="task.error" class="text-red-300">{{ task.error }}</p>
              </li>
            </ul>
          </section>

          <section v-if="selected.managed" aria-label="Application actions" class="space-y-3 border-t border-border pt-4">
            <div class="flex flex-wrap items-center gap-2">
              <form v-if="hasLiveService" aria-label="Scale application" class="flex flex-wrap items-center gap-2" @submit.prevent="mutate('scale')">
                <Label for="desired-replicas">Replicas</Label>
                <Input id="desired-replicas" v-model="desired" type="number" min="0" :max="selected.storage?.singleWriterEnforced ? 1 : undefined" step="1" required
                  class="w-20 tabular-nums" :disabled="busy || inspecting" />
                <Button type="submit" variant="outline" :disabled="busy || inspecting">Scale</Button>
                <span v-if="selected.storage?.singleWriterEnforced" class="text-xs text-muted-foreground">Max 1 (local volume)</span>
              </form>
              <Button v-if="hasLiveService" variant="outline" :disabled="busy || inspecting" @click="mutate('restart')">
                {{ retryingRestart ? 'Retry restart' : 'Restart' }}
              </Button>
              <Button v-if="hasLiveService" variant="outline" :aria-expanded="updateOpen" :disabled="busy || inspecting" @click="toggleUpdateImage">
                {{ updateOpen ? 'Cancel image update' : 'Update image' }}
              </Button>
              <Button v-if="hasLiveService && selected.kind === 'web'" variant="outline" as-child>
                <RouterLink :to="workspaceLink(swarmId, 'routes', selected.name)">
                  <Waypoints aria-hidden="true" /> Public route
                </RouterLink>
              </Button>
              <Button v-if="!confirming" id="remove-application" variant="ghost" class="text-red-300 sm:ml-auto" :disabled="busy || inspecting"
                @click="openRemoveConfirmation">Remove</Button>
            </div>
            <form v-if="updateOpen && hasLiveService" aria-label="Update application image" class="space-y-3 rounded-lg border border-border bg-muted/30 p-4" @submit.prevent="submitImageUpdate">
              <div class="grid gap-3 sm:grid-cols-2">
                <div class="space-y-1.5">
                  <Label for="update-image">Replacement image reference</Label>
                  <Input id="update-image" v-model="updateImage" class="font-mono" placeholder="ghcr.io/org/app:2.0" required :disabled="busy" />
                </div>
                <div class="space-y-1.5">
                  <Label for="update-registry">Registry credential</Label>
                  <Select
                    id="update-registry"
                    v-model="updateRegistryId"
                    :options="registryOptions"
                    placeholder="Public (no credential)"
                    :disabled="busy"
                  />
                  <p v-if="registriesError" role="alert" class="flex items-center gap-2 text-xs text-red-300">
                    <span>Could not load saved registries: {{ registriesError }}</span>
                    <button type="button" class="underline hover:text-foreground" @click="refreshRegistries">Retry</button>
                  </p>
                </div>
              </div>
              <p v-if="updateError" role="alert" class="text-sm text-red-300">{{ updateError }}</p>
              <div class="flex flex-wrap items-center gap-2">
                <Button type="submit" size="sm" :disabled="busy">{{ updating ? 'Updating image…' : 'Apply image update' }}</Button>
                <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="toggleUpdateImage">Cancel</Button>
              </div>
            </form>
            <div v-if="confirming" class="flex flex-wrap items-center gap-2">
              <p class="text-sm break-all text-muted-foreground">
                Remove {{ selected.name }} from this Swarm cluster?{{ selected.storage?.volumes.length ? ' Attached local volumes and their data will be preserved.' : '' }}
              </p>
              <Button variant="outline" class="text-red-300" :disabled="busy || inspecting" @click="mutate('remove')">Confirm removal</Button>
              <Button id="cancel-remove" variant="ghost" :disabled="busy" @click="cancelRemoveConfirmation">Cancel</Button>
            </div>
            <p v-if="actionError" role="alert" class="text-sm text-red-300">{{ actionError }}</p>
          </section>

          <ServiceTasks
            v-if="hasLiveService && selected.tasks"
            :tasks="selected.tasks"
            :service-mode="selected.serviceMode"
          />

          <ApplicationStorage
            v-if="selected.managed && hasLiveService"
            :key="`storage-${selected.id}`"
            :swarm-id="swarmId"
            :application="selected"
            :nodes="clusterNodes"
            :volumes="clusterVolumes"
            :disabled="busy || inspecting"
            @updated="refresh()"
          />

          <ApplicationSettings
            v-if="selected.managed && hasLiveService"
            :key="`settings-${selected.id}`"
            :swarm-id="swarmId"
            :application="selected"
            :disabled="busy || inspecting"
            @updated="refresh()"
          />

          <ApplicationDeployments
            v-if="selected.managed && hasLiveService"
            :key="`deployments-${selected.id}`"
            :swarm-id="swarmId"
            :application="selected"
            :disabled="busy || inspecting"
            @redeployed="refresh()"
          />

          <ApplicationGitBuild
            v-if="selected.managed && hasLiveService"
            :key="`git-${selected.id}`"
            :swarm-id="swarmId"
            :application="selected"
            :registries="registries"
            :disabled="busy || inspecting"
            @updated="refresh()"
            @deployed="refresh()"
          />

          <ApplicationLogs v-if="hasLiveService" :key="selected.id" :swarm-id="swarmId" :id="selected.id" />
        </article>
      </div>
      <div v-else-if="applications.length" class="rounded-xl border border-border bg-card p-5 text-sm text-muted-foreground">
        Select an application or service to view its details.
      </div>
    </div>

    <ClusterVolumesPanel
      :swarm-id="swarmId"
      :nodes="clusterNodes"
      :volumes="clusterVolumes"
      :loading="volumesLoading"
      :error="volumesError"
      :disabled="busy"
      @updated="refresh()"
    />
  </section>
</template>
