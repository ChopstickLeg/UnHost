<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import {
  CheckCircle2,
  HardDrive,
  KeyRound,
  Pencil,
  Plus,
  RefreshCw,
  RotateCcw,
  Settings2,
  Trash2,
  Wrench,
} from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  createRegistry,
  deleteRegistry,
  getInternalRegistry,
  listRegistries,
  provisionInternalRegistry,
  rotateInternalRegistryCredentials,
  runInternalRegistryGc,
  updateInternalRegistry,
  updateRegistry,
  validateRegistry,
  type InternalRegistryStatus,
  type RegistryCredential,
} from '@/lib/registries'

const internalStatus = ref<InternalRegistryStatus | null>(null)
const internalLoading = ref(false)
const internalError = ref('')
const internalMessage = ref('')
const internalMessageOk = ref(true)
const internalBusy = ref(false)
const internalSettingsOpen = ref(false)
const confirmingRotate = ref(false)

const internalEnabled = ref(true)
const internalLocalPort = ref('5050')
const internalPublicHostname = ref('')
const internalManageCaddy = ref(true)
const internalRetentionKeepCount = ref('5')
const internalAutoGcEnabled = ref(true)
const internalGcIntervalHours = ref('24')

const registries = ref<RegistryCredential[]>([])
const loading = ref(false)
const saving = ref(false)
const validatingId = ref<string | null>(null)
const removingId = ref<string | null>(null)
const confirmingId = ref<string | null>(null)
const listError = ref('')
const formError = ref('')
const statusById = ref<Record<string, { ok: boolean; message: string }>>({})

const formOpen = ref(false)
const editingId = ref<string | null>(null)
const editingOriginalServer = ref('')
const editingOriginalUsername = ref('')
const name = ref('')
const serverAddress = ref('')
const username = ref('')
const secret = ref('')

const busy = computed(() => saving.value || validatingId.value !== null || removingId.value !== null)
const secretRequired = computed(() =>
  !editingId.value ||
  serverAddress.value.trim() !== editingOriginalServer.value ||
  username.value.trim() !== editingOriginalUsername.value,
)
let active = true
let listController: AbortController | undefined
let internalController: AbortController | undefined

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined) return 'Unknown'
  if (bytes < 1024) return `${bytes} B`
  const units = ['KiB', 'MiB', 'GiB', 'TiB']
  let value = bytes / 1024
  let idx = 0
  while (value >= 1024 && idx < units.length - 1) {
    value /= 1024
    idx++
  }
  return `${value.toFixed(value >= 100 ? 0 : 1)} ${units[idx]}`
}

function stateBadgeClass(state: string): string {
  switch (state) {
    case 'running':
      return 'border-emerald-500/30 bg-emerald-500/15 text-emerald-300'
    case 'not_provisioned':
    case 'disabled':
      return 'border-border bg-muted text-muted-foreground'
    default:
      return 'border-amber-500/30 bg-amber-500/15 text-amber-300'
  }
}

function stateLabel(state: string): string {
  switch (state) {
    case 'running':
      return 'Running'
    case 'not_provisioned':
      return 'Auto-provisions on first build'
    case 'disabled':
      return 'Disabled'
    case 'unhealthy':
      return 'Unhealthy'
    case 'stopped':
      return 'Stopped'
    case 'conflict':
      return 'Name conflict'
    case 'docker_unavailable':
      return 'Docker unavailable'
    default:
      return state
  }
}

function syncInternalForm(status: InternalRegistryStatus) {
  internalEnabled.value = status.enabled
  internalLocalPort.value = String(status.localPort)
  internalPublicHostname.value = status.publicHostname ?? ''
  internalManageCaddy.value = status.manageCaddyRoute
  internalRetentionKeepCount.value = String(status.retentionKeepCount)
  internalAutoGcEnabled.value = status.autoGcEnabled
  internalGcIntervalHours.value = String(status.gcIntervalHours)
}

async function refreshInternal() {
  internalController?.abort()
  const controller = new AbortController()
  internalController = controller
  internalLoading.value = true
  internalError.value = ''
  try {
    const status = await getInternalRegistry(controller.signal)
    if (controller.signal.aborted || !active) return
    internalStatus.value = status
    if (!internalSettingsOpen.value) {
      syncInternalForm(status)
    }
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      internalError.value = errorMessage(cause)
    }
  } finally {
    if (internalController === controller) internalLoading.value = false
  }
}

function toggleInternalSettings() {
  internalError.value = ''
  if (!internalSettingsOpen.value && internalStatus.value) {
    syncInternalForm(internalStatus.value)
  }
  internalSettingsOpen.value = !internalSettingsOpen.value
}

async function saveInternalSettings() {
  if (internalBusy.value) return
  internalError.value = ''
  internalMessage.value = ''

  const parsedPort = Number.parseInt(String(internalLocalPort.value).trim(), 10)
  if (!Number.isInteger(parsedPort) || parsedPort < 1024 || parsedPort > 65535) {
    internalError.value = 'Local port must be an integer between 1024 and 65535.'
    return
  }
  const parsedKeep = Number.parseInt(String(internalRetentionKeepCount.value).trim(), 10)
  if (!Number.isInteger(parsedKeep) || parsedKeep < 1 || parsedKeep > 100) {
    internalError.value = 'Retention keep count must be between 1 and 100.'
    return
  }
  const parsedInterval = Number.parseInt(String(internalGcIntervalHours.value).trim(), 10)
  if (!Number.isInteger(parsedInterval) || parsedInterval < 1 || parsedInterval > 168) {
    internalError.value = 'Garbage collection interval must be between 1 and 168 hours.'
    return
  }

  const trimmedHostname = internalPublicHostname.value.trim()
  internalBusy.value = true
  try {
    const updated = await updateInternalRegistry({
      enabled: internalEnabled.value,
      localPort: parsedPort,
      ...(trimmedHostname ? { publicHostname: trimmedHostname } : { clearPublicHostname: true }),
      manageCaddyRoute: internalManageCaddy.value,
      retentionKeepCount: parsedKeep,
      autoGcEnabled: internalAutoGcEnabled.value,
      gcIntervalHours: parsedInterval,
    })
    if (!active) return
    internalStatus.value = updated
    syncInternalForm(updated)
    internalSettingsOpen.value = false
    internalMessageOk.value = true
    internalMessage.value = 'Saved internal registry settings.'
  } catch (cause) {
    if (active) internalError.value = errorMessage(cause)
  } finally {
    internalBusy.value = false
  }
}

async function handleProvisionInternal() {
  if (internalBusy.value) return
  internalError.value = ''
  internalMessage.value = ''
  internalBusy.value = true
  try {
    const updated = await provisionInternalRegistry()
    if (!active) return
    internalStatus.value = updated
    syncInternalForm(updated)
    internalMessageOk.value = updated.healthy
    internalMessage.value = updated.healthy
      ? `Internal registry is running and healthy at ${updated.effectiveHost}.`
      : (updated.error ?? 'Internal registry was provisioned but is not yet healthy.')
  } catch (cause) {
    if (active) internalError.value = errorMessage(cause)
  } finally {
    internalBusy.value = false
  }
}

async function handleRunGc() {
  if (internalBusy.value) return
  internalError.value = ''
  internalMessage.value = ''
  internalBusy.value = true
  try {
    const result = await runInternalRegistryGc()
    if (!active) return
    internalMessageOk.value = result.succeeded
    const reclaimedNote = result.reclaimedBytes && result.reclaimedBytes > 0
      ? ` Reclaimed ${formatBytes(result.reclaimedBytes)}.`
      : ''
    internalMessage.value = `${result.summary}${reclaimedNote}`
    await refreshInternal()
  } catch (cause) {
    if (active) internalError.value = errorMessage(cause)
  } finally {
    internalBusy.value = false
  }
}

async function handleRotateCredentials() {
  if (internalBusy.value) return
  internalError.value = ''
  internalMessage.value = ''
  internalBusy.value = true
  try {
    const updated = await rotateInternalRegistryCredentials()
    if (!active) return
    confirmingRotate.value = false
    internalStatus.value = updated
    internalMessageOk.value = true
    internalMessage.value = 'Rotated internal registry credentials and reloaded authentication.'
  } catch (cause) {
    if (active) internalError.value = errorMessage(cause)
  } finally {
    internalBusy.value = false
  }
}

function resetForm() {
  editingId.value = null
  editingOriginalServer.value = ''
  editingOriginalUsername.value = ''
  name.value = ''
  serverAddress.value = ''
  username.value = ''
  secret.value = ''
  formError.value = ''
}

function openCreate() {
  resetForm()
  formOpen.value = true
}

function openEdit(credential: RegistryCredential) {
  editingId.value = credential.id
  editingOriginalServer.value = credential.serverAddress
  editingOriginalUsername.value = credential.username
  name.value = credential.name
  serverAddress.value = credential.serverAddress
  username.value = credential.username
  secret.value = ''
  formError.value = ''
  formOpen.value = true
}

function closeForm() {
  formOpen.value = false
  resetForm()
}

async function refresh() {
  listController?.abort()
  const controller = new AbortController()
  listController = controller
  loading.value = true
  listError.value = ''
  try {
    const items = await listRegistries(controller.signal)
    if (controller.signal.aborted || !active) return
    registries.value = items
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      listError.value = errorMessage(cause)
    }
  } finally {
    if (listController === controller) loading.value = false
  }
}

async function refreshAll() {
  await Promise.all([refresh(), refreshInternal()])
}

async function submit() {
  if (busy.value) return
  formError.value = ''
  const trimmedName = name.value.trim()
  const trimmedServer = serverAddress.value.trim()
  const trimmedUser = username.value.trim()
  if (!trimmedName || !trimmedServer || !trimmedUser) {
    formError.value = 'Enter a name, registry server address, and username.'
    return
  }
  if (secretRequired.value && !secret.value) {
    formError.value = editingId.value
      ? 'Re-enter the password or access token when changing the server address or username.'
      : 'Enter a password or access token.'
    return
  }

  saving.value = true
  try {
    if (editingId.value) {
      const updated = await updateRegistry(editingId.value, {
        name: trimmedName,
        serverAddress: trimmedServer,
        username: trimmedUser,
        ...(secret.value ? { secret: secret.value } : {}),
      })
      if (!active) return
      statusById.value = {
        ...statusById.value,
        [updated.id]: {
          ok: updated.verified !== false,
          message: updated.validationMessage ?? `Saved changes for ${updated.serverAddress}.`,
        },
      }
    } else {
      const created = await createRegistry({
        name: trimmedName,
        serverAddress: trimmedServer,
        username: trimmedUser,
        secret: secret.value,
      })
      if (!active) return
      statusById.value = {
        ...statusById.value,
        [created.id]: {
          ok: created.verified !== false,
          message: created.validationMessage ?? `Saved credentials for ${created.serverAddress}.`,
        },
      }
    }
    closeForm()
    await refresh()
  } catch (cause) {
    if (active) formError.value = errorMessage(cause)
  } finally {
    saving.value = false
  }
}

async function validate(credential: RegistryCredential) {
  if (busy.value) return
  validatingId.value = credential.id
  try {
    const result = await validateRegistry(credential.id)
    if (!active) return
    statusById.value = {
      ...statusById.value,
      [credential.id]: { ok: result.valid && result.verified !== false, message: result.message },
    }
  } catch (cause) {
    if (!active) return
    statusById.value = {
      ...statusById.value,
      [credential.id]: { ok: false, message: errorMessage(cause) },
    }
  } finally {
    validatingId.value = null
  }
}

async function remove(credential: RegistryCredential) {
  if (busy.value) return
  removingId.value = credential.id
  try {
    await deleteRegistry(credential.id)
    if (!active) return
    confirmingId.value = null
    if (editingId.value === credential.id) closeForm()
    const nextStatus = { ...statusById.value }
    delete nextStatus[credential.id]
    statusById.value = nextStatus
    await refresh()
  } catch (cause) {
    if (active) {
      statusById.value = {
        ...statusById.value,
        [credential.id]: { ok: false, message: errorMessage(cause) },
      }
    }
  } finally {
    removingId.value = null
  }
}

onMounted(() => { void refreshAll() })
onBeforeUnmount(() => {
  active = false
  listController?.abort()
  internalController?.abort()
})
</script>

<template>
  <section aria-labelledby="registries-heading" class="space-y-6">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 id="registries-heading" class="text-3xl font-semibold tracking-tight">Registries</h2>
        <p class="mt-1 text-sm text-muted-foreground">
          Manage the built-in UnHost container registry for zero-config Git builds across all clusters, plus optional external private registry credentials.
        </p>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button variant="outline" :disabled="loading || internalLoading || busy || internalBusy" @click="refreshAll">
          <RefreshCw aria-hidden="true" /> Refresh registries
        </Button>
        <Button v-if="!formOpen" :disabled="busy" @click="openCreate">
          <Plus aria-hidden="true" /> Add registry
        </Button>
      </div>
    </div>

    <!-- UnHost-managed Internal Container Registry -->
    <div class="space-y-4 rounded-xl border border-border bg-card p-5" aria-labelledby="internal-registry-heading">
      <div class="flex flex-wrap items-start justify-between gap-3">
        <div class="space-y-1">
          <div class="flex flex-wrap items-center gap-2">
            <HardDrive class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
            <h3 id="internal-registry-heading" class="text-lg font-semibold">UnHost internal container registry</h3>
            <span
              v-if="internalStatus"
              class="rounded-full border px-2.5 py-0.5 text-xs font-medium"
              :class="stateBadgeClass(internalStatus.state)"
            >
              {{ stateLabel(internalStatus.state) }}
            </span>
          </div>
          <p class="text-xs text-muted-foreground">
            Default push/pull registry for Git and GitHub builds across this UnHost instance and connected remote agents.
          </p>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <Button
            v-if="internalStatus?.enabled"
            variant="outline"
            size="sm"
            :disabled="internalBusy || internalLoading"
            @click="handleProvisionInternal"
          >
            <Wrench aria-hidden="true" />
            {{ internalStatus.provisioned ? 'Repair / restart' : 'Provision now' }}
          </Button>
          <Button
            v-if="internalStatus?.running"
            variant="outline"
            size="sm"
            :disabled="internalBusy || internalLoading"
            @click="handleRunGc"
          >
            <RotateCcw aria-hidden="true" /> Run garbage collection
          </Button>
          <Button
            variant="outline"
            size="sm"
            :disabled="internalBusy || internalLoading"
            @click="toggleInternalSettings"
          >
            <Settings2 aria-hidden="true" /> {{ internalSettingsOpen ? 'Close settings' : 'Configure' }}
          </Button>
        </div>
      </div>

      <p v-if="internalLoading && !internalStatus" role="status" class="text-sm text-muted-foreground">
        Checking internal registry status…
      </p>

      <template v-if="internalStatus">
        <dl class="grid gap-3 rounded-lg border border-border bg-muted/20 p-3 text-xs sm:grid-cols-2 lg:grid-cols-4">
          <div class="min-w-0">
            <dt class="text-muted-foreground">Active endpoint</dt>
            <dd class="mt-0.5 truncate font-mono font-medium">{{ internalStatus.effectiveHost }}</dd>
            <dd class="text-[11px] text-muted-foreground">
              {{ internalStatus.accessMode === 'https-domain' ? 'Direct HTTPS (all clusters & workers)' : 'Loopback + Agent mTLS gRPC tunnel' }}
            </dd>
          </div>
          <div class="min-w-0">
            <dt class="text-muted-foreground">Storage &amp; images</dt>
            <dd class="mt-0.5 font-medium">
              {{ formatBytes(internalStatus.diskUsageBytes) }}
              <span v-if="internalStatus.imageCount !== null" class="text-muted-foreground">
                · {{ internalStatus.imageCount }} {{ internalStatus.imageCount === 1 ? 'tag' : 'tags' }}
              </span>
            </dd>
            <dd class="text-[11px] text-muted-foreground">
              {{ internalStatus.repositoryCount !== null
                ? `${internalStatus.repositoryCount} managed ${internalStatus.repositoryCount === 1 ? 'repository' : 'repositories'}`
                : 'Persistent volume unhost-registry-data' }}
            </dd>
          </div>
          <div class="min-w-0">
            <dt class="text-muted-foreground">Retention &amp; GC</dt>
            <dd class="mt-0.5 font-medium">Keep latest {{ internalStatus.retentionKeepCount }} builds/app</dd>
            <dd class="text-[11px] text-muted-foreground">
              {{ internalStatus.autoGcEnabled ? `Auto GC every ${internalStatus.gcIntervalHours}h` : 'Manual GC only' }}
            </dd>
          </div>
          <div class="min-w-0">
            <dt class="text-muted-foreground">Last garbage collection</dt>
            <dd class="mt-0.5 font-medium">
              {{ internalStatus.lastGcAt ? new Date(internalStatus.lastGcAt).toLocaleString() : 'Never run' }}
            </dd>
            <dd v-if="internalStatus.lastGcSummary" class="truncate text-[11px] text-muted-foreground" :title="internalStatus.lastGcSummary">
              {{ internalStatus.lastGcSummary }}
            </dd>
          </div>
        </dl>

        <p v-if="internalStatus.error" role="alert" class="text-sm text-amber-300">
          {{ internalStatus.error }}
        </p>
        <p v-if="internalStatus.caddyRouteError" role="alert" class="text-sm text-amber-300">
          {{ internalStatus.caddyRouteError }}
        </p>

        <div v-if="internalStatus.agents.length" class="space-y-1.5">
          <p class="text-xs font-medium text-muted-foreground">Remote agent cluster access</p>
          <ul class="divide-y divide-border rounded-lg border border-border bg-background/40 text-xs">
            <li v-for="agent in internalStatus.agents" :key="agent.clusterId" class="flex flex-wrap items-center justify-between gap-2 px-3 py-2">
              <div class="min-w-0">
                <span class="font-medium">{{ agent.label || agent.hostname || agent.clusterId }}</span>
                <span v-if="agent.note" class="ml-2 text-muted-foreground">{{ agent.note }}</span>
              </div>
              <span
                class="rounded-full border px-2 py-0.5 text-[11px] font-medium"
                :class="agent.accessible ? 'border-emerald-500/30 bg-emerald-500/15 text-emerald-300' : 'border-amber-500/30 bg-amber-500/15 text-amber-300'"
              >
                {{ agent.accessible
                  ? (agent.accessMode === 'https-domain' ? 'HTTPS ready' : `gRPC tunnel :${agent.registryProxyPort}`)
                  : agent.accessMode }}
              </span>
            </li>
          </ul>
        </div>
      </template>

      <form
        v-if="internalSettingsOpen"
        aria-label="Configure internal registry"
        class="space-y-4 border-t border-border pt-4"
        @submit.prevent="saveInternalSettings"
      >
        <div class="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
          <div class="space-y-1.5">
            <Label for="internal-registry-port">Loopback port</Label>
            <Input id="internal-registry-port" v-model="internalLocalPort" type="number" min="1024" max="65535" :disabled="internalBusy" />
            <p class="text-[11px] text-muted-foreground">Bound strictly to 127.0.0.1 on the control plane (default 5050).</p>
          </div>
          <div class="space-y-1.5 sm:col-span-2">
            <Label for="internal-registry-hostname">Public HTTPS hostname (optional)</Label>
            <Input
              id="internal-registry-hostname"
              v-model="internalPublicHostname"
              class="font-mono text-xs"
              placeholder="registry.example.com (leave blank for loopback + agent gRPC tunnel)"
              :disabled="internalBusy"
            />
            <p class="text-[11px] text-muted-foreground">
              Point DNS to this server and configure a hostname for direct HTTPS pulls from all multi-node local &amp; remote Swarm workers.
            </p>
          </div>
          <div class="space-y-1.5">
            <Label for="internal-registry-retention">Retained builds per app</Label>
            <Input id="internal-registry-retention" v-model="internalRetentionKeepCount" type="number" min="1" max="100" :disabled="internalBusy" />
            <p class="text-[11px] text-muted-foreground">Active and rollback-eligible digests are always protected.</p>
          </div>
          <div class="space-y-1.5">
            <Label for="internal-registry-gc-interval">Auto GC interval (hours)</Label>
            <Input id="internal-registry-gc-interval" v-model="internalGcIntervalHours" type="number" min="1" max="168" :disabled="internalBusy || !internalAutoGcEnabled" />
          </div>
          <div class="flex flex-col justify-center gap-2 text-xs">
            <label class="flex items-center gap-2 font-medium">
              <input v-model="internalEnabled" type="checkbox" :disabled="internalBusy" />
              Enable internal container registry
            </label>
            <label class="flex items-center gap-2 font-medium">
              <input v-model="internalManageCaddy" type="checkbox" :disabled="internalBusy || !internalPublicHostname.trim()" />
              Auto-manage Caddy HTTPS route
            </label>
            <label class="flex items-center gap-2 font-medium">
              <input v-model="internalAutoGcEnabled" type="checkbox" :disabled="internalBusy" />
              Run scheduled background GC
            </label>
          </div>
        </div>
        <div class="flex flex-wrap items-center justify-between gap-2 border-t border-border pt-3">
          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" size="sm" :disabled="internalBusy">
              {{ internalBusy ? 'Saving…' : 'Save internal registry settings' }}
            </Button>
            <Button type="button" variant="ghost" size="sm" :disabled="internalBusy" @click="internalSettingsOpen = false">
              Cancel
            </Button>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <Button
              v-if="!confirmingRotate"
              type="button"
              variant="ghost"
              size="sm"
              class="text-amber-300"
              :disabled="internalBusy"
              @click="confirmingRotate = true"
            >
              Rotate credentials
            </Button>
            <template v-else>
              <span class="text-xs text-muted-foreground">Rotate internal registry password and restart container?</span>
              <Button type="button" variant="outline" size="sm" class="text-amber-300" :disabled="internalBusy" @click="handleRotateCredentials">
                Confirm rotation
              </Button>
              <Button type="button" variant="ghost" size="sm" :disabled="internalBusy" @click="confirmingRotate = false">
                Cancel
              </Button>
            </template>
          </div>
        </div>
      </form>

      <p v-if="internalError" role="alert" class="text-sm text-red-300">{{ internalError }}</p>
      <p
        v-if="internalMessage"
        :role="internalMessageOk ? 'status' : 'alert'"
        class="text-sm"
        :class="internalMessageOk ? 'text-emerald-400' : 'text-red-300'"
      >
        {{ internalMessage }}
      </p>
    </div>

    <!-- External Private Registry Credentials -->
    <div class="space-y-4">
      <div>
        <h3 class="text-lg font-semibold">External private registries</h3>
        <p class="text-xs text-muted-foreground">
          Optional credentials for GHCR, Docker Hub, or private registries when pulling external images or overriding the internal registry per app.
        </p>
      </div>

      <div v-if="formOpen" id="registry-form-panel" class="rounded-xl border border-border bg-card p-5">
        <h3 class="mb-4 text-lg font-semibold">
          {{ editingId ? 'Edit registry credential' : 'Add registry credential' }}
        </h3>
        <form
          :aria-label="editingId ? 'Edit registry credential' : 'Add registry credential'"
          class="space-y-4"
          @submit.prevent="submit"
        >
          <div class="grid gap-4 sm:grid-cols-2">
            <div class="space-y-2">
              <Label for="registry-name">Name</Label>
              <Input
                id="registry-name"
                v-model="name"
                placeholder="GitHub Container Registry"
                required
                :disabled="busy"
              />
            </div>
            <div class="space-y-2">
              <Label for="registry-server">Server address</Label>
              <Input
                id="registry-server"
                v-model="serverAddress"
                class="font-mono"
                placeholder="ghcr.io"
                required
                :disabled="busy"
              />
            </div>
            <div class="space-y-2">
              <Label for="registry-username">Username</Label>
              <Input
                id="registry-username"
                v-model="username"
                autocomplete="username"
                placeholder="registry-user"
                required
                :disabled="busy"
              />
            </div>
            <div class="space-y-2">
              <Label for="registry-secret">Password or access token</Label>
              <Input
                id="registry-secret"
                v-model="secret"
                type="password"
                autocomplete="new-password"
                :placeholder="secretRequired ? 'Enter password or token' : 'Leave blank to keep stored secret'"
                :required="secretRequired"
                :disabled="busy"
              />
            </div>
          </div>
          <p class="text-xs text-muted-foreground">
            Credentials are validated against the registry before saving. Secrets are encrypted at rest and never shown again.
          </p>
          <p v-if="formError" role="alert" class="text-sm text-red-300">{{ formError }}</p>
          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" :disabled="busy">
              {{ saving ? 'Validating and saving…' : editingId ? 'Save changes' : 'Save registry' }}
            </Button>
            <Button type="button" variant="ghost" :disabled="busy" @click="closeForm">Cancel</Button>
          </div>
        </form>
      </div>

      <p v-if="listError" role="alert" class="text-sm text-red-300">{{ listError }}</p>
      <p v-if="loading && !registries.length" role="status" class="text-sm text-muted-foreground">Loading registries…</p>
      <p v-else-if="!registries.length && !listError && !formOpen" class="text-sm text-muted-foreground">
        No private registries configured yet. Add a registry credential to deploy private images.
      </p>

      <ul v-if="registries.length" aria-label="Saved registries" class="divide-y divide-border overflow-hidden rounded-xl border border-border bg-card">
        <li v-for="credential in registries" :key="credential.id" class="space-y-3 px-5 py-4">
          <div class="flex flex-wrap items-start justify-between gap-3">
            <div class="min-w-0 space-y-1">
              <div class="flex items-center gap-2">
                <KeyRound class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
                <span class="truncate font-medium">{{ credential.name }}</span>
              </div>
              <p class="text-xs text-muted-foreground">
                <span class="font-mono">{{ credential.serverAddress }}</span> · Username: <span class="font-mono">{{ credential.username }}</span>
              </p>
            </div>
            <div class="flex flex-wrap items-center gap-2">
              <Button
                variant="outline"
                size="sm"
                :disabled="busy"
                @click="validate(credential)"
              >
                <CheckCircle2 aria-hidden="true" />
                {{ validatingId === credential.id ? 'Validating…' : 'Validate' }}
              </Button>
              <Button
                variant="outline"
                size="sm"
                :disabled="busy"
                @click="openEdit(credential)"
              >
                <Pencil aria-hidden="true" /> Edit
              </Button>
              <Button
                v-if="confirmingId !== credential.id"
                variant="ghost"
                size="sm"
                class="text-red-300"
                :disabled="busy"
                @click="confirmingId = credential.id"
              >
                <Trash2 aria-hidden="true" /> Remove
              </Button>
            </div>
          </div>

          <div v-if="confirmingId === credential.id" class="flex flex-wrap items-center gap-2 border-t border-border pt-3">
            <p v-if="credential.applicationCount && credential.applicationCount > 0" class="text-sm text-amber-300">
              Cannot remove {{ credential.name }} while it is used by {{ credential.applicationCount }}
              {{ credential.applicationCount === 1 ? 'application' : 'applications' }}.
              Switch those applications to another credential or public access first.
            </p>
            <p v-else class="text-sm text-muted-foreground">
              Remove registry credential {{ credential.name }}?
            </p>
            <Button
              v-if="!credential.applicationCount"
              variant="outline"
              size="sm"
              class="text-red-300"
              :disabled="busy"
              @click="remove(credential)"
            >
              {{ removingId === credential.id ? 'Removing…' : 'Confirm removal' }}
            </Button>
            <Button variant="ghost" size="sm" :disabled="busy" @click="confirmingId = null">Cancel</Button>
          </div>

          <p
            v-if="statusById[credential.id]"
            :role="statusById[credential.id]?.ok ? 'status' : 'alert'"
            class="text-sm"
            :class="statusById[credential.id]?.ok ? 'text-emerald-400' : 'text-red-300'"
          >
            {{ statusById[credential.id]?.message }}
          </p>
        </li>
      </ul>
    </div>
  </section>
</template>
