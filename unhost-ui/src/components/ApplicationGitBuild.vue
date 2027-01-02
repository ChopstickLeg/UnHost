<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { GitBranch, History, Pencil, Play, Trash2, Webhook } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Select, type SelectOption } from '@/components/ui/select'
import GitBuildProgress from './GitBuildProgress.vue'
import type { Application } from '@/lib/applications'
import type { RegistryCredential } from '@/lib/registries'
import type { SwarmTarget } from '@/lib/target'
import {
  cancelGitBuild,
  getBuilderStatus,
  getGitBuild,
  listApplicationBuilds,
  removeApplicationGitSource,
  streamGitBuild,
  triggerApplicationBuild,
  upsertApplicationGitSource,
  type ApplicationGitSource,
  type BuilderStatus,
  type GitBuild,
  type GitBuildSummary,
} from '@/lib/gitBuilds'
import {
  listGitHubApps,
  listGitHubBranches,
  listGitHubDockerfiles,
  listGitHubRepositories,
  type GitHubAppConnection,
  type GitHubBranch,
  type GitHubDockerfileLocation,
  type GitHubRepository,
} from '@/lib/github'

const props = defineProps<{
  swarmId: SwarmTarget
  application: Application
  registries: RegistryCredential[]
  disabled?: boolean
}>()

const emit = defineEmits<{
  updated: []
  deployed: []
}>()

const builderStatus = ref<BuilderStatus | null>(null)
const source = ref<ApplicationGitSource | null>(props.application.gitSource ?? null)
const builds = ref<GitBuildSummary[]>([])
const activeBuild = ref<GitBuild | null>(null)
const buildRefInput = ref(props.application.gitSource?.defaultRef ?? 'main')
const lastSyncedDefaultRef = ref(props.application.gitSource?.defaultRef ?? 'main')

const formOpen = ref(false)
const sourceProvider = ref<'manual' | 'github'>('github')
const repoUrl = ref('')
const defaultRef = ref('main')
const dockerfilePath = ref('Dockerfile')
const buildContext = ref('.')
const targetRepository = ref('')
const registryCredentialId = ref('')
const gitUsername = ref('')
const gitToken = ref('')
const clearGitCredentials = ref(false)

const gitHubApps = ref<GitHubAppConnection[]>([])
const gitHubAppsLoading = ref(false)
const gitHubAppsError = ref('')
const selectedGitHubAppId = ref('')
const gitHubRepos = ref<GitHubRepository[]>([])
const gitHubReposLoading = ref(false)
const gitHubReposError = ref('')
const selectedGitHubRepoKey = ref('')
const gitHubBranches = ref<GitHubBranch[]>([])
const gitHubBranchesLoading = ref(false)
const gitHubDockerfiles = ref<GitHubDockerfileLocation[]>([])
const gitHubDockerfilesLoading = ref(false)
const gitHubDockerfilesTruncated = ref(false)
const customDockerfile = ref(false)
const CUSTOM_DOCKERFILE_VALUE = '__custom__'
let dockerfileEditVersion = 0
const autoDeployEnabled = ref(false)
const autoDeployBranch = ref('main')

const loadingHistory = ref(false)
const savingSource = ref(false)
const removingSource = ref(false)
const confirmingRemove = ref(false)
const startingBuild = ref(false)
const cancelingBuild = ref(false)
const formError = ref('')
const buildError = ref('')

let active = true
let streamController: AbortController | undefined
let historyController: AbortController | undefined
let builderController: AbortController | undefined
let githubAppsController: AbortController | undefined
let githubReposController: AbortController | undefined
let githubBranchesController: AbortController | undefined
let githubDockerfilesController: AbortController | undefined

const isBuildRunning = computed(() =>
  activeBuild.value !== null &&
  (activeBuild.value.status === 'queued' || activeBuild.value.status === 'running'),
)

const busy = computed(() =>
  Boolean(props.disabled) ||
  savingSource.value ||
  removingSource.value ||
  startingBuild.value ||
  isBuildRunning.value,
)

const linkedRegistry = computed(() => {
  const id = source.value?.registryCredentialId
  return id ? props.registries.find(r => r.id === id) ?? null : null
})

const selectedGitHubRepo = computed(() => {
  if (!selectedGitHubRepoKey.value) return null
  return gitHubRepos.value.find(r => `${r.installationId}:${r.id}` === selectedGitHubRepoKey.value) ?? null
})

const gitHubAppOptions = computed<SelectOption[]>(() =>
  gitHubApps.value.map(app => ({
    value: app.id,
    label: `@${app.ownerLogin}`,
    description: app.name,
  })),
)

const gitHubRepoOptions = computed<SelectOption[]>(() =>
  gitHubRepos.value.map(repo => ({
    value: `${repo.installationId}:${repo.id}`,
    label: repo.fullName,
    description: repo.private ? 'private' : 'public',
  })),
)

const gitHubBranchOptions = computed<SelectOption[]>(() =>
  gitHubBranches.value.map(branch => ({
    value: branch.name,
    label: branch.name,
    description: branch.protected ? 'protected' : undefined,
  })),
)

const dockerfileOptions = computed<SelectOption[]>(() => [
  ...gitHubDockerfiles.value.map(item => ({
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

const dockerfileSelectValue = computed(() => {
  if (!customDockerfile.value) {
    const repoPath = resolveRepoRelativeDockerfilePath(dockerfilePath.value, buildContext.value)
    if (gitHubDockerfiles.value.some(d => d.path === repoPath)) {
      return repoPath
    }
  }
  return CUSTOM_DOCKERFILE_VALUE
})

const registryOptions = computed<SelectOption[]>(() => [
  { value: '', label: 'No credential (public / unauthenticated local registry)' },
  ...props.registries.map(registry => ({
    value: registry.id,
    label: registry.name,
    description: registry.serverAddress,
  })),
])

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function stopStream() {
  streamController?.abort()
  streamController = undefined
}

function populateSourceForm(current: ApplicationGitSource | null) {
  sourceProvider.value = !current || current.gitHubAppId ? 'github' : 'manual'
  repoUrl.value = current?.repositoryUrl ?? ''
  defaultRef.value = current?.defaultRef ?? 'main'
  dockerfilePath.value = current?.dockerfilePath ?? 'Dockerfile'
  buildContext.value = current?.buildContext ?? '.'
  targetRepository.value = current?.targetRepository ?? ''
  registryCredentialId.value = current?.registryCredentialId ?? ''
  gitUsername.value = current?.gitUsername ?? ''
  gitToken.value = ''
  clearGitCredentials.value = false
  selectedGitHubAppId.value = current?.gitHubAppId ?? ''
  selectedGitHubRepoKey.value =
    current?.gitHubInstallationId && current?.gitHubRepositoryId
      ? `${current.gitHubInstallationId}:${current.gitHubRepositoryId}`
      : ''
  autoDeployEnabled.value = Boolean(current?.autoDeployEnabled)
  autoDeployBranch.value = current?.autoDeployBranch ?? current?.defaultRef ?? 'main'
  formError.value = ''
}

async function loadGitHubAppsList() {
  githubAppsController?.abort()
  const controller = new AbortController()
  githubAppsController = controller
  gitHubAppsLoading.value = true
  gitHubAppsError.value = ''
  try {
    const items = await listGitHubApps(controller.signal)
    if (controller.signal.aborted || !active) return
    gitHubApps.value = items
    if (sourceProvider.value === 'github' && !selectedGitHubAppId.value && items.length === 1) {
      selectedGitHubAppId.value = items[0]!.id
    }
    if (selectedGitHubAppId.value) {
      await loadReposForSelectedApp(true)
    }
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      gitHubAppsError.value = errorMessage(cause)
    }
  } finally {
    if (githubAppsController === controller) gitHubAppsLoading.value = false
  }
}

async function loadReposForSelectedApp(preserveSelection = false) {
  githubReposController?.abort()
  githubBranchesController?.abort()
  githubDockerfilesController?.abort()
  gitHubRepos.value = []
  gitHubBranches.value = []
  gitHubDockerfiles.value = []
  gitHubDockerfilesTruncated.value = false
  customDockerfile.value = false
  gitHubReposError.value = ''
  if (!selectedGitHubAppId.value) {
    selectedGitHubRepoKey.value = ''
    return
  }

  const controller = new AbortController()
  githubReposController = controller
  gitHubReposLoading.value = true
  try {
    const items = await listGitHubRepositories(selectedGitHubAppId.value, undefined, controller.signal)
    if (controller.signal.aborted || !active) return
    gitHubRepos.value = items
    if (!preserveSelection || !items.some(r => `${r.installationId}:${r.id}` === selectedGitHubRepoKey.value)) {
      selectedGitHubRepoKey.value = ''
    } else if (selectedGitHubRepo.value) {
      await loadBranchesForSelectedRepo(true)
    }
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      gitHubReposError.value = errorMessage(cause)
      gitHubRepos.value = []
    }
  } finally {
    if (githubReposController === controller) gitHubReposLoading.value = false
  }
}

function markDockerfileManuallyEdited() {
  dockerfileEditVersion++
  if (githubDockerfilesController) {
    githubDockerfilesController.abort()
    githubDockerfilesController = undefined
    gitHubDockerfilesLoading.value = false
  }
}

async function loadDockerfilesForSelectedRepo(refName: string, preserveExisting = false) {
  githubDockerfilesController?.abort()
  gitHubDockerfiles.value = []
  gitHubDockerfilesTruncated.value = false
  const repo = selectedGitHubRepo.value
  if (sourceProvider.value !== 'github' || !selectedGitHubAppId.value || !repo) {
    return
  }

  const editVersionAtStart = dockerfileEditVersion
  const controller = new AbortController()
  githubDockerfilesController = controller
  gitHubDockerfilesLoading.value = true
  try {
    const result = await listGitHubDockerfiles(
      selectedGitHubAppId.value,
      repo.installationId,
      repo.fullName,
      refName,
      controller.signal,
    )
    if (controller.signal.aborted || !active || !formOpen.value || sourceProvider.value !== 'github') return
    gitHubDockerfiles.value = result.dockerfiles
    gitHubDockerfilesTruncated.value = result.truncated
    if (editVersionAtStart !== dockerfileEditVersion) {
      return
    }
    if (preserveExisting) {
      const repoPath = resolveRepoRelativeDockerfilePath(dockerfilePath.value, buildContext.value)
      customDockerfile.value = !result.dockerfiles.some(d => d.path === repoPath)
    } else if (result.dockerfiles[0]) {
      customDockerfile.value = false
      buildContext.value = result.dockerfiles[0].suggestedBuildContext
      dockerfilePath.value = contextRelativeDockerfilePath(
        result.dockerfiles[0].path,
        result.dockerfiles[0].suggestedBuildContext,
      )
    } else {
      customDockerfile.value = true
    }
  } catch {
    if (!controller.signal.aborted && active) {
      gitHubDockerfiles.value = []
      gitHubDockerfilesTruncated.value = false
    }
  } finally {
    if (githubDockerfilesController === controller) gitHubDockerfilesLoading.value = false
  }
}

function onGitHubBranchChanged(branchName: string) {
  defaultRef.value = branchName
  autoDeployBranch.value = branchName
  void loadDockerfilesForSelectedRepo(branchName, false)
}

function onDockerfileSelected(value: string) {
  markDockerfileManuallyEdited()
  if (value === CUSTOM_DOCKERFILE_VALUE) {
    customDockerfile.value = true
    return
  }
  const match = gitHubDockerfiles.value.find(item => item.path === value)
  customDockerfile.value = false
  if (match) {
    buildContext.value = match.suggestedBuildContext
    dockerfilePath.value = contextRelativeDockerfilePath(match.path, match.suggestedBuildContext)
  } else {
    dockerfilePath.value = value
  }
}

async function loadBranchesForSelectedRepo(preserveRef = false) {
  githubBranchesController?.abort()
  githubDockerfilesController?.abort()
  gitHubBranches.value = []
  gitHubDockerfiles.value = []
  gitHubDockerfilesTruncated.value = false
  const repo = selectedGitHubRepo.value
  if (!selectedGitHubAppId.value || !repo) {
    return
  }

  if (!preserveRef) {
    defaultRef.value = repo.defaultBranch || 'main'
    autoDeployBranch.value = repo.defaultBranch || 'main'
  }
  repoUrl.value = repo.cloneUrl

  const controller = new AbortController()
  githubBranchesController = controller
  gitHubBranchesLoading.value = true
  void loadDockerfilesForSelectedRepo(defaultRef.value || repo.defaultBranch || 'main', preserveRef)
  try {
    const items = await listGitHubBranches(selectedGitHubAppId.value, repo.installationId, repo.fullName, controller.signal)
    if (!controller.signal.aborted && active) {
      gitHubBranches.value = items
    }
  } catch {
    if (!controller.signal.aborted && active) {
      gitHubBranches.value = []
    }
  } finally {
    if (githubBranchesController === controller) gitHubBranchesLoading.value = false
  }
}

function selectProvider(mode: 'manual' | 'github') {
  sourceProvider.value = mode
  formError.value = ''
  if (mode === 'github') {
    if (!gitHubApps.value.length && !gitHubAppsLoading.value) {
      void loadGitHubAppsList()
    } else if (!selectedGitHubAppId.value && gitHubApps.value.length === 1) {
      selectedGitHubAppId.value = gitHubApps.value[0]!.id
      void loadReposForSelectedApp(false)
    } else if (selectedGitHubAppId.value && !gitHubRepos.value.length && !gitHubReposLoading.value) {
      void loadReposForSelectedApp(true)
    } else if (selectedGitHubRepo.value && !gitHubBranches.value.length && !gitHubBranchesLoading.value) {
      void loadBranchesForSelectedRepo(true)
    } else if (
      selectedGitHubRepo.value &&
      !gitHubDockerfiles.value.length &&
      !customDockerfile.value &&
      !gitHubDockerfilesLoading.value
    ) {
      void loadDockerfilesForSelectedRepo(defaultRef.value || selectedGitHubRepo.value.defaultBranch || 'main', true)
    }
  } else {
    githubReposController?.abort()
    githubBranchesController?.abort()
    githubDockerfilesController?.abort()
    gitHubReposLoading.value = false
    gitHubBranchesLoading.value = false
    gitHubDockerfilesLoading.value = false
    autoDeployEnabled.value = false
  }
}

function openSourceForm() {
  populateSourceForm(source.value)
  formOpen.value = true
  confirmingRemove.value = false
  if (!builderStatus.value) void loadBuilderStatus()
  void loadGitHubAppsList()
}

function closeSourceForm() {
  githubReposController?.abort()
  githubBranchesController?.abort()
  githubDockerfilesController?.abort()
  gitHubReposLoading.value = false
  gitHubBranchesLoading.value = false
  gitHubDockerfilesLoading.value = false
  formOpen.value = false
  gitToken.value = ''
  formError.value = ''
}

async function loadBuilderStatus() {
  builderController?.abort()
  const controller = new AbortController()
  builderController = controller
  try {
    const status = await getBuilderStatus(controller.signal)
    if (!controller.signal.aborted && active) builderStatus.value = status
  } catch {
    // Non-fatal informational badge.
  }
}

async function refreshBuilds(autoOpenRunning = true) {
  historyController?.abort()
  const controller = new AbortController()
  historyController = controller
  loadingHistory.value = true
  try {
    const list = await listApplicationBuilds(props.swarmId, props.application.id, controller.signal)
    if (controller.signal.aborted || !active) return
    builds.value = list
    if (autoOpenRunning) {
      const running = list.find(b => b.status === 'queued' || b.status === 'running')
      if (running && activeBuild.value?.id !== running.id) {
        await openBuild(running.id)
      }
    }
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      buildError.value = errorMessage(cause)
    }
  } finally {
    if (historyController === controller) loadingHistory.value = false
  }
}

async function saveSource() {
  if (savingSource.value || isBuildRunning.value) return
  formError.value = ''

  if (sourceProvider.value === 'github') {
    const repo = selectedGitHubRepo.value
    const fallbackRepoId = source.value?.gitHubRepositoryId ?? null
    const fallbackInstId = source.value?.gitHubInstallationId ?? null
    const fallbackFullName = source.value?.gitHubRepositoryFullName ?? null
    const usingExistingMatch =
      !repo &&
      selectedGitHubAppId.value &&
      selectedGitHubAppId.value === source.value?.gitHubAppId &&
      fallbackInstId &&
      fallbackRepoId &&
      fallbackFullName &&
      selectedGitHubRepoKey.value === `${fallbackInstId}:${fallbackRepoId}`

    if (!selectedGitHubAppId.value || (!repo && !usingExistingMatch)) {
      formError.value = 'Select a connected GitHub App and repository.'
      return
    }
    if (!targetRepository.value.trim() && registryCredentialId.value) {
      formError.value = 'Enter a custom target image repository when selecting an external registry credential, or clear both to use the UnHost internal registry.'
      return
    }

    const effectiveDefaultRef = defaultRef.value.trim() || repo?.defaultBranch || 'main'
    const effectiveBranch = autoDeployBranch.value.trim() || effectiveDefaultRef

    savingSource.value = true
    try {
      const saved = await upsertApplicationGitSource(props.swarmId, props.application.id, {
        repositoryUrl: repo?.cloneUrl ?? source.value!.repositoryUrl,
        defaultRef: effectiveDefaultRef,
        dockerfilePath: dockerfilePath.value.trim() || 'Dockerfile',
        buildContext: buildContext.value.trim() || '.',
        targetRepository: targetRepository.value.trim() || null,
        registryCredentialId: targetRepository.value.trim() ? (registryCredentialId.value || null) : null,
        gitHubAppId: selectedGitHubAppId.value,
        gitHubInstallationId: repo?.installationId ?? fallbackInstId,
        gitHubRepositoryId: repo?.id ?? fallbackRepoId,
        gitHubRepositoryFullName: repo?.fullName ?? fallbackFullName,
        autoDeployEnabled: autoDeployEnabled.value,
        autoDeployBranch: autoDeployEnabled.value ? effectiveBranch : null,
      })
      if (!active) return
      source.value = saved
      buildRefInput.value = saved.defaultRef
      lastSyncedDefaultRef.value = saved.defaultRef
      formOpen.value = false
      emit('updated')
    } catch (cause) {
      if (active) formError.value = errorMessage(cause)
    } finally {
      savingSource.value = false
    }
    return
  }

  if (!repoUrl.value.trim()) {
    formError.value = 'Enter an HTTPS Git repository URL.'
    return
  }
  if (!targetRepository.value.trim() && registryCredentialId.value) {
    formError.value = 'Enter a custom target image repository when selecting an external registry credential, or clear both to use the UnHost internal registry.'
    return
  }

  savingSource.value = true
  try {
    const saved = await upsertApplicationGitSource(props.swarmId, props.application.id, {
      repositoryUrl: repoUrl.value.trim(),
      defaultRef: defaultRef.value.trim() || 'main',
      dockerfilePath: dockerfilePath.value.trim() || 'Dockerfile',
      buildContext: buildContext.value.trim() || '.',
      targetRepository: targetRepository.value.trim() || null,
      registryCredentialId: targetRepository.value.trim() ? (registryCredentialId.value || null) : null,
      gitUsername: clearGitCredentials.value ? null : (gitUsername.value.trim() || null),
      gitToken: clearGitCredentials.value ? null : (gitToken.value || null),
      clearGitCredentials: clearGitCredentials.value,
    })
    if (!active) return
    source.value = saved
    buildRefInput.value = saved.defaultRef
    lastSyncedDefaultRef.value = saved.defaultRef
    gitToken.value = ''
    formOpen.value = false
    emit('updated')
  } catch (cause) {
    if (active) formError.value = errorMessage(cause)
  } finally {
    savingSource.value = false
  }
}

async function removeSource() {
  if (removingSource.value || isBuildRunning.value) return
  buildError.value = ''
  removingSource.value = true
  try {
    await removeApplicationGitSource(props.swarmId, props.application.id)
    if (!active) return
    source.value = null
    confirmingRemove.value = false
    formOpen.value = false
    emit('updated')
  } catch (cause) {
    if (active) buildError.value = errorMessage(cause)
  } finally {
    removingSource.value = false
  }
}

async function startBuild() {
  if (startingBuild.value || isBuildRunning.value || !source.value) return
  buildError.value = ''
  const revision = buildRefInput.value.trim() || source.value.defaultRef
  startingBuild.value = true
  try {
    const started = await triggerApplicationBuild(props.swarmId, props.application.id, revision)
    if (!active) return
    activeBuild.value = started
    await refreshBuilds(false)
    void attachBuildStream(started.id)
  } catch (cause) {
    if (active) buildError.value = errorMessage(cause)
  } finally {
    startingBuild.value = false
  }
}

async function openBuild(buildId: string) {
  stopStream()
  buildError.value = ''
  try {
    const full = await getGitBuild(props.swarmId, buildId)
    if (!active) return
    activeBuild.value = full
    if (full.status === 'queued' || full.status === 'running') {
      void attachBuildStream(full.id)
    }
  } catch (cause) {
    if (active) buildError.value = errorMessage(cause)
  }
}

const maxBrowserLogChars = 512 * 1024

function appendBoundedLog(build: GitBuild, line: string): GitBuild {
  const addition = line + '\n'
  if (build.logs.length + addition.length <= maxBrowserLogChars) {
    return { ...build, logs: build.logs + addition }
  }
  return build.logTruncated ? build : { ...build, logTruncated: true }
}

function isTerminalStatus(status: string) {
  return status !== 'queued' && status !== 'running'
}

async function attachBuildStream(buildId: string) {
  stopStream()
  const controller = new AbortController()
  streamController = controller
  let delayMs = 1000

  while (active && !controller.signal.aborted) {
    let receivedDone = false
    try {
      await streamGitBuild({ target: props.swarmId, buildId, signal: controller.signal }, (event) => {
        if (!active || controller.signal.aborted) return
        if (event.kind === 'snapshot') {
          activeBuild.value = event.build
          delayMs = 1000
        } else if (event.kind === 'log' && activeBuild.value) {
          activeBuild.value = appendBoundedLog(activeBuild.value, event.log.text)
        } else if (event.kind === 'stage' && activeBuild.value) {
          activeBuild.value = {
            ...activeBuild.value,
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
          activeBuild.value = event.build
          void refreshBuilds(false)
          if (event.build.status === 'succeeded') {
            emit('deployed')
          }
        }
      })
    } catch (cause) {
      if (controller.signal.aborted || !active) return
      buildError.value = errorMessage(cause)
    }

    if (receivedDone || controller.signal.aborted || !active) return

    try {
      const latest = await getGitBuild(props.swarmId, buildId, controller.signal)
      if (!active || controller.signal.aborted) return
      activeBuild.value = latest
      buildError.value = ''
      if (latest.status !== 'queued' && latest.status !== 'running') {
        void refreshBuilds(false)
        if (latest.status === 'succeeded') emit('deployed')
        return
      }
    } catch (cause) {
      if (controller.signal.aborted || !active) return
      buildError.value = errorMessage(cause)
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

async function handleCancelBuild(buildId: string) {
  if (cancelingBuild.value) return
  cancelingBuild.value = true
  try {
    const updated = await cancelGitBuild(props.swarmId, buildId)
    if (
      active &&
      activeBuild.value?.id === buildId &&
      (!isTerminalStatus(activeBuild.value.status) || isTerminalStatus(updated.status))
    ) {
      activeBuild.value = updated
    }
  } catch (cause) {
    if (active) buildError.value = errorMessage(cause)
  } finally {
    cancelingBuild.value = false
  }
}

function formatTimestamp(ms: number) {
  return new Date(ms).toLocaleString()
}

function summaryBadgeColor(status: string) {
  if (status === 'succeeded') return 'text-emerald-400'
  if (status === 'failed' || status === 'canceled') return 'text-red-300'
  return 'text-amber-300'
}

watch(
  () => props.application.gitSource,
  (next, prev) => {
    source.value = next ?? null
    if (next) {
      if (
        !isBuildRunning.value &&
        !formOpen.value &&
        next.defaultRef !== lastSyncedDefaultRef.value &&
        (buildRefInput.value === '' || buildRefInput.value === lastSyncedDefaultRef.value)
      ) {
        buildRefInput.value = next.defaultRef
      }
      lastSyncedDefaultRef.value = next.defaultRef
    }
    if (next && !prev) {
      void loadBuilderStatus()
      void refreshBuilds(true)
    }
  },
)

onMounted(() => {
  if (source.value) {
    void loadBuilderStatus()
    void refreshBuilds(true)
  }
})

onBeforeUnmount(() => {
  active = false
  gitToken.value = ''
  stopStream()
  historyController?.abort()
  builderController?.abort()
  githubAppsController?.abort()
  githubReposController?.abort()
  githubBranchesController?.abort()
  githubDockerfilesController?.abort()
})
</script>

<template>
  <section aria-labelledby="git-builds-heading" class="space-y-4 border-t border-border pt-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex flex-wrap items-center gap-2">
        <GitBranch class="size-4 text-muted-foreground" aria-hidden="true" />
        <h4 id="git-builds-heading" class="text-sm font-medium">Git source &amp; builds</h4>
        <span
          v-if="builderStatus"
          class="rounded-full border px-2 py-0.5 text-[11px]"
          :class="builderStatus.reachable ? 'border-emerald-500/30 text-emerald-300' : 'border-amber-500/30 text-amber-300'"
        >
          {{ builderStatus.reachable
            ? (builderStatus.mode === 'dedicated-docker' ? 'Dedicated builder ready' : 'Local builder ready')
            : (builderStatus.configured ? 'Builder unreachable' : 'Builder disabled') }}
        </span>
        <span
          v-if="source?.autoDeployEnabled"
          class="inline-flex items-center gap-1 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-2 py-0.5 text-[11px] text-emerald-300"
        >
          <Webhook class="size-3" aria-hidden="true" />
          Auto-deploy: {{ source.autoDeployBranch || source.defaultRef }}
        </span>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button v-if="!formOpen && !source" type="button" variant="outline" size="sm" :disabled="busy" @click="openSourceForm">
          Configure Git source
        </Button>
        <Button v-if="!formOpen && source" type="button" variant="outline" size="sm" :disabled="busy" @click="openSourceForm">
          <Pencil class="size-3.5" aria-hidden="true" /> Edit source
        </Button>
        <Button
          v-if="!formOpen && source && !confirmingRemove"
          type="button"
          variant="ghost"
          size="sm"
          class="text-red-300"
          :disabled="busy"
          @click="confirmingRemove = true"
        >
          <Trash2 class="size-3.5" aria-hidden="true" /> Detach
        </Button>
      </div>
    </div>

    <div v-if="confirmingRemove" class="flex flex-wrap items-center gap-2 rounded-md border border-border bg-muted/30 p-3 text-sm">
      <span class="text-muted-foreground">Detach the Git source from {{ application.name }}? The running service will not be affected.</span>
      <Button type="button" variant="outline" size="sm" class="text-red-300" :disabled="removingSource" @click="removeSource">
        {{ removingSource ? 'Detaching…' : 'Confirm detach' }}
      </Button>
      <Button type="button" variant="ghost" size="sm" :disabled="removingSource" @click="confirmingRemove = false">Cancel</Button>
    </div>

    <form v-if="formOpen" aria-label="Configure Git source" class="space-y-3 rounded-lg border border-border bg-muted/30 p-4" @submit.prevent="saveSource">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <div role="tablist" aria-label="Git source provider" class="flex w-fit rounded-lg border border-input bg-muted p-0.5">
          <button
            type="button"
            role="tab"
            :aria-selected="sourceProvider === 'github'"
            :disabled="savingSource"
            class="h-7 rounded-md px-3 text-xs text-muted-foreground hover:text-foreground aria-selected:bg-card aria-selected:text-foreground"
            @click="selectProvider('github')"
          >
            GitHub App
          </button>
          <button
            type="button"
            role="tab"
            :aria-selected="sourceProvider === 'manual'"
            :disabled="savingSource"
            class="h-7 rounded-md px-3 text-xs text-muted-foreground hover:text-foreground aria-selected:bg-card aria-selected:text-foreground"
            @click="selectProvider('manual')"
          >
            HTTPS URL
          </button>
        </div>
        <RouterLink :to="{ name: 'github' }" class="text-xs text-muted-foreground underline hover:text-foreground">
          Manage GitHub Apps
        </RouterLink>
      </div>

      <div v-if="sourceProvider === 'github'" class="grid gap-3 sm:grid-cols-2">
        <div class="space-y-1">
          <Label for="git-source-github-app">Connected GitHub account</Label>
          <Select
            id="git-source-github-app"
            v-model="selectedGitHubAppId"
            :options="gitHubAppOptions"
            :placeholder="gitHubAppsLoading ? 'Loading GitHub accounts…' : 'Select a GitHub account…'"
            :disabled="savingSource || gitHubAppsLoading"
            @change="loadReposForSelectedApp(false)"
          />
          <p v-if="gitHubAppsError" role="alert" class="text-xs text-red-300">{{ gitHubAppsError }}</p>
          <p v-else-if="!gitHubAppsLoading && !gitHubApps.length" class="text-xs text-muted-foreground">
            No GitHub accounts connected yet. Connect one on the <RouterLink :to="{ name: 'github' }" class="underline">GitHub</RouterLink> page first.
          </p>
        </div>

        <div class="space-y-1">
          <Label for="git-source-github-repo">GitHub repository</Label>
          <Select
            id="git-source-github-repo"
            v-model="selectedGitHubRepoKey"
            :options="gitHubRepoOptions"
            :placeholder="gitHubReposLoading ? 'Loading repositories…' : 'Select a repository…'"
            :disabled="savingSource || !selectedGitHubAppId || gitHubReposLoading"
            @change="loadBranchesForSelectedRepo(false)"
          />
          <p v-if="gitHubReposError" role="alert" class="text-xs text-red-300">{{ gitHubReposError }}</p>
        </div>

        <div class="space-y-1">
          <Label for="git-source-ref">Default branch</Label>
          <Select
            v-if="gitHubBranches.length"
            id="git-source-ref"
            :model-value="defaultRef"
            :options="gitHubBranchOptions"
            :placeholder="gitHubBranchesLoading ? 'Loading branches…' : 'Select a branch…'"
            :disabled="savingSource || gitHubBranchesLoading"
            class="font-mono text-xs"
            @change="onGitHubBranchChanged"
          />
          <Input v-else id="git-source-ref" v-model="defaultRef" class="font-mono text-xs" placeholder="main" required :disabled="savingSource" />
        </div>

        <div class="space-y-1">
          <Label
            :for="gitHubDockerfiles.length && !customDockerfile
              ? 'git-source-dockerfile-select'
              : 'git-source-dockerfile'"
          >
            Dockerfile path
          </Label>
          <Select
            v-if="gitHubDockerfiles.length"
            id="git-source-dockerfile-select"
            aria-label="Dockerfile path"
            :model-value="dockerfileSelectValue"
            :options="dockerfileOptions"
            :placeholder="gitHubDockerfilesLoading ? 'Scanning repository…' : 'Select a Dockerfile…'"
            :disabled="savingSource || gitHubDockerfilesLoading"
            class="font-mono text-xs"
            @change="onDockerfileSelected"
          />
          <Input
            v-if="!gitHubDockerfiles.length || customDockerfile"
            id="git-source-dockerfile"
            v-model="dockerfilePath"
            class="font-mono text-xs"
            :placeholder="gitHubDockerfilesLoading ? 'Scanning for Dockerfiles…' : 'Dockerfile'"
            :disabled="savingSource"
            @input="markDockerfileManuallyEdited()"
          />
          <p v-if="gitHubDockerfilesTruncated" class="text-[11px] text-muted-foreground">
            Large repository tree was truncated; pick Custom path… if your Dockerfile is not listed.
          </p>
        </div>
        <div class="space-y-1">
          <Label for="git-source-context">Build context</Label>
          <Input
            id="git-source-context"
            v-model="buildContext"
            class="font-mono text-xs"
            placeholder="."
            :disabled="savingSource"
            @input="markDockerfileManuallyEdited()"
          />
        </div>

        <div class="space-y-2 rounded-md border border-border bg-background/40 p-3 sm:col-span-2">
          <label class="flex items-center gap-2 text-xs font-medium">
            <input v-model="autoDeployEnabled" type="checkbox" :disabled="savingSource" />
            Automatically build &amp; deploy on verified GitHub push webhooks
          </label>
          <div v-if="autoDeployEnabled" class="space-y-1 pt-1 sm:max-w-xs">
            <Label for="git-source-autodeploy-branch" class="text-xs">Watched branch</Label>
            <Select
              v-if="gitHubBranches.length"
              id="git-source-autodeploy-branch"
              v-model="autoDeployBranch"
              :options="gitHubBranchOptions"
              placeholder="Select watched branch…"
              :disabled="savingSource"
              class="h-8 font-mono text-xs"
            />
            <Input
              v-else
              id="git-source-autodeploy-branch"
              v-model="autoDeployBranch"
              class="font-mono text-xs"
              placeholder="main"
              required
              :disabled="savingSource"
            />
            <p class="text-[11px] text-muted-foreground">
              Only verified push webhooks for this exact branch start builds. Overlapping pushes coalesce to the latest commit.
            </p>
          </div>
        </div>
      </div>

      <div v-else class="grid gap-3 sm:grid-cols-2">
        <div class="space-y-1 sm:col-span-2">
          <Label for="git-source-url">HTTPS repository URL</Label>
          <Input id="git-source-url" v-model="repoUrl" class="font-mono text-xs" placeholder="https://github.com/org/app.git" required :disabled="savingSource" />
        </div>
        <div class="space-y-1">
          <Label for="git-source-ref">Default branch or commit</Label>
          <Input id="git-source-ref" v-model="defaultRef" class="font-mono text-xs" placeholder="main" required :disabled="savingSource" />
        </div>
        <div class="space-y-1">
          <Label for="git-source-dockerfile">Dockerfile path</Label>
          <Input id="git-source-dockerfile" v-model="dockerfilePath" class="font-mono text-xs" placeholder="Dockerfile" :disabled="savingSource" />
        </div>
        <div class="space-y-1">
          <Label for="git-source-context">Build context</Label>
          <Input id="git-source-context" v-model="buildContext" class="font-mono text-xs" placeholder="." :disabled="savingSource" />
        </div>
      </div>

      <details :open="Boolean(targetRepository.trim() || registryCredentialId)" class="rounded-md border border-border bg-background/40 p-3">
        <summary class="cursor-pointer text-xs font-medium text-muted-foreground hover:text-foreground">
          Container registry override (optional — defaults to UnHost internal registry)
        </summary>
        <div class="mt-3 grid gap-3 sm:grid-cols-2">
          <div class="space-y-1">
            <Label for="git-source-target">Target image repository (optional)</Label>
            <Input
              id="git-source-target"
              v-model="targetRepository"
              class="font-mono text-xs"
              placeholder="Leave blank for UnHost internal registry (e.g. ghcr.io/org/my-app)"
              :disabled="savingSource"
            />
            <p class="text-[11px] text-muted-foreground">
              Leave empty to use the UnHost-managed internal registry automatically.
            </p>
          </div>
          <div class="space-y-1">
            <Label for="git-source-registry">Container registry credential (optional)</Label>
            <Select
              id="git-source-registry"
              v-model="registryCredentialId"
              :options="registryOptions"
              placeholder="Automatic (UnHost internal) / Public"
              :disabled="savingSource"
            />
          </div>
        </div>
      </details>

      <div v-if="sourceProvider === 'manual'" class="space-y-2 border-t border-border pt-3">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="text-xs font-medium">Private repository authentication (optional)</span>
          <label v-if="source?.hasGitCredentials" class="flex items-center gap-1.5 text-xs text-muted-foreground">
            <input v-model="clearGitCredentials" type="checkbox" :disabled="savingSource" />
            Switch to public (clear stored token)
          </label>
        </div>
        <div v-if="!clearGitCredentials" class="grid gap-3 sm:grid-cols-2">
          <div class="space-y-1">
            <Label for="git-source-user">Git username</Label>
            <Input id="git-source-user" v-model="gitUsername" autocomplete="username" class="text-xs" placeholder="x-access-token or username" :disabled="savingSource" />
          </div>
          <div class="space-y-1">
            <Label for="git-source-token">Access token or password</Label>
            <Input
              id="git-source-token"
              v-model="gitToken"
              type="password"
              autocomplete="new-password"
              class="text-xs"
              :placeholder="source?.hasGitCredentials ? 'Leave blank to keep stored token' : 'Personal access token'"
              :disabled="savingSource"
            />
          </div>
        </div>
        <p class="text-xs text-muted-foreground">
          Git tokens are encrypted at rest and never returned in API responses or build logs.
        </p>
      </div>

      <p v-if="formError" role="alert" class="text-sm text-red-300">{{ formError }}</p>
      <div class="flex flex-wrap items-center gap-2">
        <Button type="submit" size="sm" :disabled="savingSource || (sourceProvider === 'github' && gitHubDockerfilesLoading)">
          {{ savingSource ? 'Saving…' : (sourceProvider === 'github' && gitHubDockerfilesLoading ? 'Scanning Dockerfiles…' : 'Save Git source') }}
        </Button>
        <Button type="button" variant="ghost" size="sm" :disabled="savingSource" @click="closeSourceForm">Cancel</Button>
      </div>
    </form>

    <div v-else-if="source" class="space-y-3 rounded-lg border border-border bg-muted/15 p-4">
      <dl class="grid gap-2 text-xs sm:grid-cols-2">
        <div class="min-w-0 sm:col-span-2">
          <dt class="text-muted-foreground">Repository</dt>
          <dd class="truncate font-mono" :title="source.repositoryUrl">
            {{ source.gitHubRepositoryFullName ? `${source.gitHubRepositoryFullName} (${source.repositoryUrl})` : source.repositoryUrl }}
          </dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Target repository</dt>
          <dd class="truncate font-mono">
            <template v-if="source.useInternalRegistry || !source.targetRepository">
              UnHost internal registry
              <span v-if="source.effectiveTargetRepository" class="text-muted-foreground">
                ({{ source.effectiveTargetRepository }})
              </span>
            </template>
            <template v-else>{{ source.targetRepository }}</template>
          </dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Authentication</dt>
          <dd class="truncate">
            {{ source.gitHubAppId
              ? 'GitHub App (short-lived installation token)'
              : (source.hasGitCredentials ? `Private (${source.gitUsername})` : 'Public HTTPS') }}
          </dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Dockerfile / Context</dt>
          <dd class="truncate font-mono">{{ source.dockerfilePath }} ({{ source.buildContext }})</dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Auto-deploy on push</dt>
          <dd class="truncate">
            {{ source.autoDeployEnabled
              ? `Enabled on branch '${source.autoDeployBranch || source.defaultRef}'`
              : 'Manual builds only' }}
          </dd>
        </div>
        <div class="min-w-0 sm:col-span-2">
          <dt class="text-muted-foreground">Registry credential</dt>
          <dd class="truncate">
            {{ linkedRegistry
              ? `${linkedRegistry.name} (${linkedRegistry.serverAddress})`
              : (source.useInternalRegistry || !source.targetRepository
                ? 'UnHost Internal Registry (automatic)'
                : 'None (unauthenticated)') }}
          </dd>
        </div>
      </dl>

      <form aria-label="Build and deploy from Git" class="flex flex-wrap items-end gap-2 border-t border-border pt-3" @submit.prevent="startBuild">
        <div class="min-w-48 flex-1 space-y-1">
          <Label for="git-build-ref" class="text-xs">Branch, tag, or commit SHA</Label>
          <Input id="git-build-ref" v-model="buildRefInput" class="font-mono text-xs" placeholder="main or commit SHA" required :disabled="busy" />
        </div>
        <Button type="submit" size="sm" :disabled="busy || builderStatus?.configured === false">
          <Play class="size-3.5" aria-hidden="true" /> {{ startingBuild ? 'Starting…' : isBuildRunning ? 'Building…' : 'Build & deploy' }}
        </Button>
      </form>
    </div>

    <p v-else class="text-xs text-muted-foreground">
      No Git source configured. Attach a GitHub App repository or HTTPS Git URL to build a branch or commit with its Dockerfile and deploy by digest.
    </p>

    <p v-if="buildError" role="alert" class="text-sm text-red-300">{{ buildError }}</p>

    <GitBuildProgress
      v-if="activeBuild"
      :build="activeBuild"
      :existing-application="true"
      :canceling="cancelingBuild"
      @cancel="handleCancelBuild"
    />

    <div v-if="builds.length" class="space-y-2">
      <div class="flex items-center gap-1.5 text-xs font-medium text-muted-foreground">
        <History class="size-3.5" aria-hidden="true" />
        <span>Recent builds</span>
      </div>
      <ul aria-label="Git build history" class="divide-y divide-border overflow-hidden rounded-lg border border-border bg-background/40 text-xs">
        <li v-for="item in builds" :key="item.id">
          <button
            type="button"
            class="flex w-full flex-wrap items-center justify-between gap-2 px-3 py-2 text-left hover:bg-muted/50"
            :class="{ 'bg-muted/60': activeBuild?.id === item.id }"
            :title="item.triggerSummary ?? undefined"
            @click="openBuild(item.id)"
          >
            <div class="flex min-w-0 flex-wrap items-center gap-2">
              <span class="font-medium capitalize" :class="summaryBadgeColor(item.status)">{{ item.status }}</span>
              <span
                v-if="item.trigger === 'github_push'"
                class="rounded-full border border-border px-1.5 py-0.5 text-[10px] text-muted-foreground"
              >
                GitHub push
              </span>
              <span v-if="item.failedStage" class="text-red-300">({{ item.failedStage }})</span>
              <code class="truncate">{{ item.requestedRef.length === 40 ? item.requestedRef.slice(0, 7) : item.requestedRef }}</code>
              <code v-if="item.resolvedCommit && item.resolvedCommit !== item.requestedRef" class="text-muted-foreground">{{ item.resolvedCommit.slice(0, 7) }}</code>
            </div>
            <span class="text-muted-foreground">{{ formatTimestamp(item.createdAt) }}</span>
          </button>
        </li>
      </ul>
    </div>
    <p v-else-if="loadingHistory" role="status" class="text-xs text-muted-foreground">Loading build history…</p>
  </section>
</template>
