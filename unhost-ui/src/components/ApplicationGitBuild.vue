<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { GitBranch, History, Pencil, Play, Trash2 } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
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
const repoUrl = ref('')
const defaultRef = ref('main')
const dockerfilePath = ref('Dockerfile')
const buildContext = ref('.')
const targetRepository = ref('')
const registryCredentialId = ref('')
const gitUsername = ref('')
const gitToken = ref('')
const clearGitCredentials = ref(false)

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

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function stopStream() {
  streamController?.abort()
  streamController = undefined
}

function populateSourceForm(current: ApplicationGitSource | null) {
  repoUrl.value = current?.repositoryUrl ?? ''
  defaultRef.value = current?.defaultRef ?? 'main'
  dockerfilePath.value = current?.dockerfilePath ?? 'Dockerfile'
  buildContext.value = current?.buildContext ?? '.'
  targetRepository.value = current?.targetRepository ?? ''
  registryCredentialId.value = current?.registryCredentialId ?? ''
  gitUsername.value = current?.gitUsername ?? ''
  gitToken.value = ''
  clearGitCredentials.value = false
  formError.value = ''
}

function openSourceForm() {
  populateSourceForm(source.value)
  formOpen.value = true
  confirmingRemove.value = false
  if (!builderStatus.value) void loadBuilderStatus()
}

function closeSourceForm() {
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
  if (!repoUrl.value.trim() || !targetRepository.value.trim()) {
    formError.value = 'Enter both a Git repository URL and a target image repository.'
    return
  }

  savingSource.value = true
  try {
    const saved = await upsertApplicationGitSource(props.swarmId, props.application.id, {
      repositoryUrl: repoUrl.value.trim(),
      defaultRef: defaultRef.value.trim() || 'main',
      dockerfilePath: dockerfilePath.value.trim() || 'Dockerfile',
      buildContext: buildContext.value.trim() || '.',
      targetRepository: targetRepository.value.trim(),
      registryCredentialId: registryCredentialId.value || null,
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

    // Stream ended cleanly or errored before "done": poll build status and reconnect if still active.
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
      // Only update the revision input if the operator has not edited it away from the previous default,
      // so background polling never overwrites a branch or commit SHA being typed.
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
      <div class="grid gap-3 sm:grid-cols-2">
        <div class="space-y-1 sm:col-span-2">
          <Label for="git-source-url">HTTPS repository URL</Label>
          <Input id="git-source-url" v-model="repoUrl" class="font-mono text-xs" placeholder="https://github.com/org/app.git" required :disabled="savingSource" />
        </div>
        <div class="space-y-1">
          <Label for="git-source-ref">Default branch or commit</Label>
          <Input id="git-source-ref" v-model="defaultRef" class="font-mono text-xs" placeholder="main" required :disabled="savingSource" />
        </div>
        <div class="space-y-1">
          <Label for="git-source-target">Target image repository</Label>
          <Input id="git-source-target" v-model="targetRepository" class="font-mono text-xs" placeholder="ghcr.io/org/my-app" required :disabled="savingSource" />
        </div>
        <div class="space-y-1">
          <Label for="git-source-dockerfile">Dockerfile path</Label>
          <Input id="git-source-dockerfile" v-model="dockerfilePath" class="font-mono text-xs" placeholder="Dockerfile" :disabled="savingSource" />
        </div>
        <div class="space-y-1">
          <Label for="git-source-context">Build context</Label>
          <Input id="git-source-context" v-model="buildContext" class="font-mono text-xs" placeholder="." :disabled="savingSource" />
        </div>
        <div class="space-y-1 sm:col-span-2">
          <Label for="git-source-registry">Push &amp; pull registry credential</Label>
          <select
            id="git-source-registry"
            v-model="registryCredentialId"
            :disabled="savingSource"
            class="h-9 w-full rounded-md border border-input bg-background px-3 py-1 text-sm text-foreground shadow-xs outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50 disabled:opacity-60"
          >
            <option value="">No credential (public / unauthenticated local registry)</option>
            <option v-for="registry in registries" :key="registry.id" :value="registry.id">
              {{ registry.name }} ({{ registry.serverAddress }})
            </option>
          </select>
        </div>
      </div>

      <div class="space-y-2 border-t border-border pt-3">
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
        <Button type="submit" size="sm" :disabled="savingSource">{{ savingSource ? 'Saving…' : 'Save Git source' }}</Button>
        <Button type="button" variant="ghost" size="sm" :disabled="savingSource" @click="closeSourceForm">Cancel</Button>
      </div>
    </form>

    <div v-else-if="source" class="space-y-3 rounded-lg border border-border bg-muted/15 p-4">
      <dl class="grid gap-2 text-xs sm:grid-cols-2">
        <div class="min-w-0 sm:col-span-2">
          <dt class="text-muted-foreground">Repository</dt>
          <dd class="truncate font-mono" :title="source.repositoryUrl">{{ source.repositoryUrl }}</dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Target repository</dt>
          <dd class="truncate font-mono">{{ source.targetRepository }}</dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Authentication</dt>
          <dd class="truncate">{{ source.hasGitCredentials ? `Private (${source.gitUsername})` : 'Public HTTPS' }}</dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Dockerfile / Context</dt>
          <dd class="truncate font-mono">{{ source.dockerfilePath }} ({{ source.buildContext }})</dd>
        </div>
        <div class="min-w-0">
          <dt class="text-muted-foreground">Registry credential</dt>
          <dd class="truncate">{{ linkedRegistry ? `${linkedRegistry.name} (${linkedRegistry.serverAddress})` : 'None (unauthenticated)' }}</dd>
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
      No Git source configured. Attach a public or private HTTPS Git repository to build a branch or commit with its Dockerfile and deploy by digest.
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
            @click="openBuild(item.id)"
          >
            <div class="flex min-w-0 flex-wrap items-center gap-2">
              <span class="font-medium capitalize" :class="summaryBadgeColor(item.status)">{{ item.status }}</span>
              <span v-if="item.failedStage" class="text-red-300">({{ item.failedStage }})</span>
              <code class="truncate">{{ item.requestedRef }}</code>
              <code v-if="item.resolvedCommit" class="text-muted-foreground">{{ item.resolvedCommit.slice(0, 7) }}</code>
            </div>
            <span class="text-muted-foreground">{{ formatTimestamp(item.createdAt) }}</span>
          </button>
        </li>
      </ul>
    </div>
    <p v-else-if="loadingHistory" role="status" class="text-xs text-muted-foreground">Loading build history…</p>
  </section>
</template>
