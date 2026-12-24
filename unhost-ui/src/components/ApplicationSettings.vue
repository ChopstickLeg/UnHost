<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { KeyRound, Plus, RotateCw, Trash2 } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  createApplicationSecret,
  removeApplicationSecret,
  rotateApplicationSecret,
  updateApplicationEnvironment,
  type Application,
  type ApplicationSecret,
  type EnvironmentVariable,
} from '@/lib/applications'
import type { SwarmTarget } from '@/lib/target'

const props = defineProps<{
  swarmId: SwarmTarget
  application: Application
  disabled?: boolean
}>()

const emit = defineEmits<{ updated: [] }>()

interface DraftEnvRow {
  id: number
  name: string
  value: string
}

let nextRowId = 1

const envEditing = ref(false)
const envRows = ref<DraftEnvRow[]>([])
const envVersion = ref<number | null>(null)
const envSaving = ref(false)
const envError = ref('')

const secretAddOpen = ref(false)
const addSecretVersion = ref<number | null>(null)
const newSecretName = ref('')
const newSecretTarget = ref('')
const newSecretValue = ref('')
const newSecretMultiline = ref(false)
const secretAdding = ref(false)
const secretAddError = ref('')

const rotatingSecretName = ref<string | null>(null)
const rotateVersion = ref<number | null>(null)
const rotateSecretId = ref<string | null>(null)
const rotateValue = ref('')
const rotateMultiline = ref(false)
const rotating = ref(false)
const rotateError = ref('')

const confirmingRemoveName = ref<string | null>(null)
const confirmRemoveVersion = ref<number | null>(null)
const confirmRemoveSecretId = ref<string | null>(null)
const removingSecretName = ref<string | null>(null)
const secretActionError = ref('')

const busy = computed(() =>
  Boolean(props.disabled) ||
  envSaving.value ||
  secretAdding.value ||
  rotating.value ||
  removingSecretName.value !== null,
)

const settings = computed(() => props.application.settings ?? null)
const desiredEnv = computed(() => settings.value?.environmentVariables ?? [])
const activeEnvMap = computed(() => {
  const map = new Map<string, string>()
  for (const item of settings.value?.activeEnvironmentVariables ?? []) {
    map.set(item.name, item.value)
  }
  return map
})

const removedActiveEnv = computed(() => {
  if (!settings.value?.activeEnvironmentVariables) return []
  const desiredKeys = new Set(desiredEnv.value.map(item => item.name))
  return settings.value.activeEnvironmentVariables.filter(item => !desiredKeys.has(item.name))
})

const desiredSecrets = computed(() => settings.value?.secrets ?? [])
const activeVersionsBySecretKey = computed(() => {
  const map = new Map<string, number[]>()
  for (const secret of settings.value?.activeSecrets ?? []) {
    const key = `${secret.managed === false ? 'external' : 'managed'}:${secret.name}:${secret.target}`
    const versions = map.get(key) ?? []
    if (!versions.includes(secret.version)) {
      versions.push(secret.version)
      versions.sort((a, b) => a - b)
      map.set(key, versions)
    }
  }
  return map
})

const removedActiveSecrets = computed(() => {
  if (!settings.value?.activeSecrets) return []
  const desiredKeys = new Set(desiredSecrets.value.map(item => `${item.managed === false ? 'external' : 'managed'}:${item.name}:${item.target}`))
  return settings.value.activeSecrets.filter(item => !desiredKeys.has(`${item.managed === false ? 'external' : 'managed'}:${item.name}:${item.target}`))
})

const syncSummary = computed(() => {
  const current = settings.value
  if (!current) return null
  if (current.runningTaskCount === 0) {
    return props.application.desiredReplicas === 0
      ? { tone: 'text-muted-foreground', text: 'Scaled to 0 replicas' }
      : { tone: 'text-amber-300', text: 'Waiting for a running task to apply settings' }
  }
  if (current.taskSpecsComplete === false) {
    return current.activeEnvironmentVariables === null
      ? { tone: 'text-amber-300', text: 'Active settings unavailable for running tasks' }
      : { tone: 'text-amber-300', text: 'Active settings partially unavailable · some running tasks omitted specifications' }
  }
  if (!current.runningTasksConsistent) {
    return current.activeEnvironmentVariables === null
      ? { tone: 'text-amber-300', text: 'Active settings unavailable for running tasks' }
      : { tone: 'text-amber-300', text: 'Rollout in progress · running tasks have mixed settings' }
  }
  if (!current.inSync) {
    return { tone: 'text-amber-300', text: 'Rollout pending · running tasks still use previous settings' }
  }
  return {
    tone: 'text-emerald-400',
    text: `Active on ${current.runningTaskCount} running ${current.runningTaskCount === 1 ? 'task' : 'tasks'}`,
  }
})

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function clearSensitiveInputs() {
  newSecretValue.value = ''
  rotateValue.value = ''
}

function resetForms() {
  clearSensitiveInputs()
  envEditing.value = false
  envRows.value = []
  envVersion.value = null
  envError.value = ''
  secretAddOpen.value = false
  addSecretVersion.value = null
  newSecretName.value = ''
  newSecretTarget.value = ''
  newSecretMultiline.value = false
  secretAddError.value = ''
  rotatingSecretName.value = null
  rotateVersion.value = null
  rotateSecretId.value = null
  rotateMultiline.value = false
  rotateError.value = ''
  confirmingRemoveName.value = null
  confirmRemoveVersion.value = null
  confirmRemoveSecretId.value = null
  secretActionError.value = ''
}

watch(() => props.application.id, () => { resetForms() })
watch(desiredSecrets, list => {
  if (rotatingSecretName.value && !list.some(item => item.managed !== false && item.name === rotatingSecretName.value)) {
    cancelRotate()
  }
  if (confirmingRemoveName.value && !list.some(item => item.managed !== false && item.name === confirmingRemoveName.value)) {
    cancelRemoveSecret()
  }
})
onBeforeUnmount(() => { clearSensitiveInputs() })

function openEnvEditor() {
  envError.value = ''
  envVersion.value = props.application.version ?? null
  envRows.value = desiredEnv.value.map(item => ({
    id: nextRowId++,
    name: item.name,
    value: item.value,
  }))
  if (!envRows.value.length) {
    envRows.value.push({ id: nextRowId++, name: '', value: '' })
  }
  envEditing.value = true
}

function cancelEnvEditor() {
  envEditing.value = false
  envRows.value = []
  envVersion.value = null
  envError.value = ''
}

function addEnvRow() {
  envRows.value.push({ id: nextRowId++, name: '', value: '' })
}

function removeEnvRow(id: number) {
  envRows.value = envRows.value.filter(row => row.id !== id)
}

async function submitEnv() {
  if (busy.value) return
  envError.value = ''
  const version = envVersion.value ?? props.application.version
  if (version === null || version === undefined) {
    envError.value = 'Refresh the application before updating environment variables.'
    return
  }

  const variables: EnvironmentVariable[] = []
  const seen = new Set<string>()
  for (const row of envRows.value) {
    const trimmedName = row.name.trim()
    if (!trimmedName && !row.value) continue
    if (!trimmedName) {
      envError.value = 'Every environment variable needs a name.'
      return
    }
    if (seen.has(trimmedName)) {
      envError.value = `Duplicate environment variable '${trimmedName}'.`
      return
    }
    seen.add(trimmedName)
    variables.push({ name: trimmedName, value: row.value })
  }

  envSaving.value = true
  try {
    await updateApplicationEnvironment(props.swarmId, props.application.id, version, variables)
    envEditing.value = false
    envRows.value = []
    envVersion.value = null
    emit('updated')
  } catch (cause) {
    envError.value = errorMessage(cause)
  } finally {
    envSaving.value = false
  }
}

function toggleAddSecret() {
  secretAddOpen.value = !secretAddOpen.value
  secretAddError.value = ''
  newSecretValue.value = ''
  if (secretAddOpen.value) {
    addSecretVersion.value = props.application.version ?? null
  } else {
    addSecretVersion.value = null
    newSecretName.value = ''
    newSecretTarget.value = ''
    newSecretMultiline.value = false
  }
}

async function submitAddSecret() {
  if (busy.value) return
  secretAddError.value = ''
  const version = addSecretVersion.value ?? props.application.version
  if (version === null || version === undefined) {
    secretAddError.value = 'Refresh the application before adding a secret.'
    return
  }

  const trimmedName = newSecretName.value.trim()
  const trimmedTarget = newSecretTarget.value.trim()
  if (!trimmedName || !newSecretValue.value) {
    secretAddError.value = 'Enter a secret name and value.'
    return
  }

  secretAdding.value = true
  try {
    await createApplicationSecret(props.swarmId, props.application.id, version, {
      name: trimmedName,
      value: newSecretValue.value,
      ...(trimmedTarget ? { target: trimmedTarget } : {}),
    })
    addSecretVersion.value = null
    newSecretName.value = ''
    newSecretTarget.value = ''
    newSecretValue.value = ''
    newSecretMultiline.value = false
    secretAddOpen.value = false
    emit('updated')
  } catch (cause) {
    secretAddError.value = errorMessage(cause)
  } finally {
    secretAdding.value = false
  }
}

function openRotate(secret: ApplicationSecret) {
  rotateError.value = ''
  secretActionError.value = ''
  confirmingRemoveName.value = null
  confirmRemoveVersion.value = null
  confirmRemoveSecretId.value = null
  rotateValue.value = ''
  rotateMultiline.value = false
  rotateVersion.value = props.application.version ?? null
  rotateSecretId.value = secret.secretId
  rotatingSecretName.value = secret.name
}

function cancelRotate() {
  rotatingSecretName.value = null
  rotateVersion.value = null
  rotateSecretId.value = null
  rotateValue.value = ''
  rotateMultiline.value = false
  rotateError.value = ''
}

function isRotateStale(secret: ApplicationSecret) {
  return rotatingSecretName.value === secret.name &&
    rotateSecretId.value !== null &&
    secret.secretId !== rotateSecretId.value
}

async function submitRotate(secret: ApplicationSecret) {
  if (busy.value) return
  rotateError.value = ''
  if (isRotateStale(secret)) {
    rotateError.value = 'This secret changed while the form was open. Cancel and reopen Rotate to update the latest version.'
    return
  }
  const version = rotateVersion.value ?? props.application.version
  if (version === null || version === undefined) {
    rotateError.value = 'Refresh the application before rotating a secret.'
    return
  }
  if (!rotateValue.value) {
    rotateError.value = 'Enter a new secret value.'
    return
  }

  rotating.value = true
  try {
    await rotateApplicationSecret(props.swarmId, props.application.id, version, secret.name, rotateValue.value)
    cancelRotate()
    emit('updated')
  } catch (cause) {
    rotateError.value = errorMessage(cause)
  } finally {
    rotating.value = false
  }
}

function openRemoveSecret(secret: ApplicationSecret) {
  secretActionError.value = ''
  if (rotatingSecretName.value === secret.name) cancelRotate()
  confirmingRemoveName.value = secret.name
  confirmRemoveVersion.value = props.application.version ?? null
  confirmRemoveSecretId.value = secret.secretId
}

function cancelRemoveSecret() {
  confirmingRemoveName.value = null
  confirmRemoveVersion.value = null
  confirmRemoveSecretId.value = null
}

function isRemoveStale(secret: ApplicationSecret) {
  return confirmingRemoveName.value === secret.name &&
    confirmRemoveSecretId.value !== null &&
    secret.secretId !== confirmRemoveSecretId.value
}

async function confirmRemoveSecret(secret: ApplicationSecret) {
  if (busy.value) return
  secretActionError.value = ''
  if (isRemoveStale(secret)) {
    secretActionError.value = 'This secret changed while confirmation was open. Cancel and confirm removal again.'
    return
  }
  const version = confirmRemoveVersion.value ?? props.application.version
  if (version === null || version === undefined) {
    secretActionError.value = 'Refresh the application before removing a secret.'
    return
  }

  removingSecretName.value = secret.name
  try {
    await removeApplicationSecret(props.swarmId, props.application.id, version, secret.name)
    cancelRemoveSecret()
    if (rotatingSecretName.value === secret.name) cancelRotate()
    emit('updated')
  } catch (cause) {
    secretActionError.value = errorMessage(cause)
  } finally {
    removingSecretName.value = null
  }
}

function formatTimestamp(ms: number | null) {
  if (!ms) return null
  return new Date(ms).toLocaleString()
}

function envActiveState(item: EnvironmentVariable) {
  if (item.activeStatus) return item.activeStatus
  if (settings.value?.taskSpecsComplete === false && (settings.value?.runningTaskCount ?? 0) > 0) {
    return 'unknown'
  }
  if (!settings.value?.activeEnvironmentVariables) {
    return (settings.value?.runningTaskCount ?? 0) > 0 ? 'unknown' : 'waiting'
  }
  if (!activeEnvMap.value.has(item.name)) return 'adding'
  if (activeEnvMap.value.get(item.name) !== item.value) return 'changing'
  if (!settings.value.runningTasksConsistent) return 'mixed'
  return 'active'
}

function envRunningValuesLabel(item: EnvironmentVariable) {
  if (item.runningValues && item.runningValues.length > 0) {
    return item.runningValues.join(', ')
  }
  return activeEnvMap.value.get(item.name) ?? ''
}

function isAddVersionStale() {
  return secretAddOpen.value &&
    addSecretVersion.value !== null &&
    props.application.version !== undefined &&
    props.application.version !== null &&
    props.application.version !== addSecretVersion.value
}

function acknowledgeLatestAddVersion() {
  addSecretVersion.value = props.application.version ?? null
  secretAddError.value = ''
}

function isRotateVersionStale(secret: ApplicationSecret) {
  return rotatingSecretName.value === secret.name &&
    !isRotateStale(secret) &&
    rotateVersion.value !== null &&
    props.application.version !== undefined &&
    props.application.version !== null &&
    props.application.version !== rotateVersion.value
}

function acknowledgeLatestRotateVersion() {
  rotateVersion.value = props.application.version ?? null
  rotateError.value = ''
}

function isRemoveVersionStale(secret: ApplicationSecret) {
  return confirmingRemoveName.value === secret.name &&
    !isRemoveStale(secret) &&
    confirmRemoveVersion.value !== null &&
    props.application.version !== undefined &&
    props.application.version !== null &&
    props.application.version !== confirmRemoveVersion.value
}

function acknowledgeLatestRemoveVersion() {
  confirmRemoveVersion.value = props.application.version ?? null
  secretActionError.value = ''
}

function isEnvVersionStale() {
  return envEditing.value &&
    envVersion.value !== null &&
    props.application.version !== undefined &&
    props.application.version !== null &&
    props.application.version !== envVersion.value
}

function reloadLatestEnv() {
  openEnvEditor()
}

function secretBadge(secret: ApplicationSecret) {
  if (secret.managed === false) {
    return secret.activeOnRunningTasks
      ? { tone: 'text-muted-foreground', text: 'External · active' }
      : { tone: 'text-muted-foreground', text: 'External · read-only' }
  }
  if (secret.activeOnRunningTasks) {
    return { tone: 'text-emerald-400', text: `v${secret.version} active` }
  }
  if (secret.activeVersion !== null) {
    return { tone: 'text-amber-300', text: `v${secret.activeVersion} running → v${secret.version} rolling out` }
  }
  if (settings.value?.activeSecrets === null && (settings.value?.runningTaskCount ?? 0) > 0) {
    return { tone: 'text-amber-300', text: `v${secret.version} active state unknown` }
  }
  if (settings.value?.taskSpecsComplete === false && (settings.value?.runningTaskCount ?? 0) > 0) {
    return { tone: 'text-amber-300', text: `v${secret.version} active state partially unavailable` }
  }
  const activeVersions = activeVersionsBySecretKey.value.get(`managed:${secret.name}:${secret.target}`)
  if (activeVersions && activeVersions.length > 0) {
    if (activeVersions.length === 1 && activeVersions[0] === secret.version) {
      return { tone: 'text-amber-300', text: `v${secret.version} rolling out (partial)` }
    }
    const label = activeVersions.map(v => `v${v}`).join(', ')
    return { tone: 'text-amber-300', text: `${label} running → v${secret.version} rolling out` }
  }
  if ((settings.value?.runningTaskCount ?? 0) > 0) {
    return { tone: 'text-amber-300', text: `v${secret.version} rolling out` }
  }
  return { tone: 'text-muted-foreground', text: `v${secret.version} configured` }
}
</script>

<template>
  <section v-if="settings" aria-labelledby="runtime-settings-heading" class="space-y-5 border-t border-border pt-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <h4 id="runtime-settings-heading" class="text-sm font-semibold">Runtime settings</h4>
      <p v-if="syncSummary" class="text-xs" :class="syncSummary.tone">{{ syncSummary.text }}</p>
    </div>

    <div class="space-y-3">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h5 class="text-sm font-medium">Environment variables</h5>
          <p class="text-xs text-muted-foreground">
            Non-sensitive runtime configuration. Store passwords, tokens, and keys in Secrets below.
          </p>
        </div>
        <Button v-if="!envEditing" variant="outline" size="sm" :disabled="busy" @click="openEnvEditor">
          Edit environment variables
        </Button>
      </div>

      <form v-if="envEditing" aria-label="Edit environment variables" class="space-y-3 rounded-lg border border-border bg-muted/30 p-4" @submit.prevent="submitEnv">
        <div v-if="envRows.length" class="space-y-2">
          <div v-for="(row, index) in envRows" :key="row.id" class="grid gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,1.5fr)_auto] sm:items-end">
            <div class="space-y-1">
              <Label :for="`env-name-${row.id}`" class="text-xs">Name</Label>
              <Input :id="`env-name-${row.id}`" v-model="row.name" class="font-mono text-xs"
                :placeholder="index === 0 ? 'LOG_LEVEL' : 'KEY'" :disabled="busy" />
            </div>
            <div class="space-y-1">
              <Label :for="`env-value-${row.id}`" class="text-xs">Value</Label>
              <Input :id="`env-value-${row.id}`" v-model="row.value" class="font-mono text-xs"
                :placeholder="index === 0 ? 'info' : 'value'" :disabled="busy" />
            </div>
            <Button type="button" variant="ghost" size="icon-sm" :aria-label="`Remove variable ${row.name || index + 1}`"
              :disabled="busy" @click="removeEnvRow(row.id)">
              <Trash2 aria-hidden="true" />
            </Button>
          </div>
        </div>
        <p v-else class="text-xs text-muted-foreground">All environment variables will be cleared on apply.</p>
        <p v-if="isEnvVersionStale()" role="status" class="flex flex-wrap items-center gap-2 text-xs text-amber-300">
          <span>The application changed while this editor was open. Reload to avoid overwriting concurrent changes.</span>
          <button type="button" class="underline hover:text-foreground" :disabled="busy" @click="reloadLatestEnv">
            Reload latest environment (discards edits)
          </button>
        </p>
        <p v-if="envError" role="alert" class="text-sm text-red-300">{{ envError }}</p>
        <div class="flex flex-wrap items-center gap-2">
          <Button type="button" variant="outline" size="sm" :disabled="busy" @click="addEnvRow">
            <Plus aria-hidden="true" /> Add variable
          </Button>
          <Button type="submit" size="sm" :disabled="busy">{{ envSaving ? 'Applying…' : 'Apply environment variables' }}</Button>
          <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="cancelEnvEditor">Cancel</Button>
        </div>
      </form>

      <div v-else>
        <ul v-if="desiredEnv.length || removedActiveEnv.length" aria-label="Configured environment variables"
          class="divide-y divide-border rounded-lg border border-border text-xs">
          <li v-for="(item, index) in desiredEnv" :key="`${item.name}-${index}`" class="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1 px-3 py-2">
            <div class="min-w-0 flex-1 break-all font-mono">
              <span class="font-medium text-foreground">{{ item.name }}</span>=<span class="text-muted-foreground">{{ item.value }}</span>
            </div>
            <span v-if="envActiveState(item) === 'active'" class="shrink-0 text-emerald-400">Active</span>
            <span v-else-if="envActiveState(item) === 'mixed'" class="shrink-0 text-amber-300">
              Rolling out (mixed<template v-if="envRunningValuesLabel(item)">: <code class="font-mono">{{ envRunningValuesLabel(item) }}</code></template>)
            </span>
            <span v-else-if="envActiveState(item) === 'changing'" class="shrink-0 text-amber-300">
              Running: <code class="font-mono">{{ envRunningValuesLabel(item) }}</code>
            </span>
            <span v-else-if="envActiveState(item) === 'adding'" class="shrink-0 text-amber-300">Rolling out</span>
            <span v-else-if="envActiveState(item) === 'unknown'" class="shrink-0 text-amber-300">Active state unknown</span>
            <span v-else class="shrink-0 text-muted-foreground">Configured</span>
          </li>
          <li v-for="(item, index) in removedActiveEnv" :key="`removed-${item.name}-${index}`" class="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1 bg-muted/20 px-3 py-2">
            <div class="min-w-0 flex-1 break-all font-mono text-muted-foreground line-through">
              {{ item.name }}={{ item.runningValues?.length ? item.runningValues.join(', ') : item.value }}
            </div>
            <span class="shrink-0 text-amber-300">Removing on rollout</span>
          </li>
        </ul>
        <p v-else class="text-xs text-muted-foreground">No environment variables configured.</p>
      </div>
    </div>

    <div class="space-y-3 border-t border-border pt-4">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h5 class="flex items-center gap-1.5 text-sm font-medium">
            <KeyRound class="size-3.5" aria-hidden="true" /> Secrets
          </h5>
          <p class="text-xs text-muted-foreground">
            Delivered as read-only files under <code class="font-mono">/run/secrets/&lt;target&gt;</code> via Docker Swarm. Values are write-only and never displayed.
          </p>
        </div>
        <Button variant="outline" size="sm" :aria-expanded="secretAddOpen" :disabled="busy" @click="toggleAddSecret">
          <Plus v-if="!secretAddOpen" aria-hidden="true" /> {{ secretAddOpen ? 'Cancel' : 'Add secret' }}
        </Button>
      </div>

      <form v-if="secretAddOpen" aria-label="Add application secret" class="space-y-3 rounded-lg border border-border bg-muted/30 p-4" @submit.prevent="submitAddSecret">
        <div class="grid gap-3 sm:grid-cols-2">
          <div class="space-y-1.5">
            <Label for="new-secret-name">Secret name</Label>
            <Input id="new-secret-name" v-model="newSecretName" class="font-mono" placeholder="db_password" required :disabled="busy" />
          </div>
          <div class="space-y-1.5">
            <Label for="new-secret-target">Mount filename (optional)</Label>
            <Input id="new-secret-target" v-model="newSecretTarget" class="font-mono"
              :placeholder="newSecretName.trim() || 'db_password'" :disabled="busy" />
            <p class="text-xs text-muted-foreground">
              Container path: <code class="font-mono">/run/secrets/{{ newSecretTarget.trim() || newSecretName.trim() || '&lt;name&gt;' }}</code>
            </p>
          </div>
        </div>
        <div class="space-y-1.5">
          <div class="flex items-center justify-between gap-2">
            <Label for="new-secret-value">Secret value</Label>
            <button type="button" class="text-xs text-muted-foreground underline hover:text-foreground" :disabled="busy"
              @click="newSecretMultiline = !newSecretMultiline">
              {{ newSecretMultiline ? 'Use single-line masked input' : 'Use multiline input (PEM / JSON)' }}
            </button>
          </div>
          <textarea v-if="newSecretMultiline" id="new-secret-value" v-model="newSecretValue" rows="4" required
            autocomplete="off" spellcheck="false" :disabled="busy"
            class="w-full rounded-md border border-input bg-background px-3 py-2 font-mono text-xs text-foreground shadow-xs outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50 disabled:opacity-60"
            placeholder="Paste multiline secret value" />
          <Input v-else id="new-secret-value" v-model="newSecretValue" type="password" autocomplete="new-password" required
            :disabled="busy" placeholder="Enter secret value" />
        </div>
        <p v-if="isAddVersionStale()" role="status" class="flex flex-wrap items-center gap-2 text-xs text-amber-300">
          <span>The application changed while this form was open.</span>
          <button type="button" class="underline hover:text-foreground" :disabled="busy" @click="acknowledgeLatestAddVersion">
            Use latest version
          </button>
        </p>
        <p v-if="secretAddError" role="alert" class="text-sm text-red-300">{{ secretAddError }}</p>
        <div class="flex flex-wrap items-center gap-2">
          <Button type="submit" size="sm" :disabled="busy">{{ secretAdding ? 'Saving secret…' : 'Save secret' }}</Button>
          <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="toggleAddSecret">Cancel</Button>
        </div>
      </form>

      <p v-if="secretActionError" role="alert" class="text-sm text-red-300">{{ secretActionError }}</p>

      <ul v-if="desiredSecrets.length || removedActiveSecrets.length" aria-label="Configured secrets"
        class="divide-y divide-border rounded-lg border border-border text-xs">
        <li v-for="secret in desiredSecrets" :key="`${secret.managed === false ? 'ext' : 'own'}-${secret.secretId}-${secret.name}-${secret.target}`" class="space-y-2.5 px-3 py-3">
          <div class="flex flex-wrap items-start justify-between gap-2">
            <div class="min-w-0 space-y-0.5">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-mono text-sm font-medium text-foreground">{{ secret.name }}</span>
                <span :class="secretBadge(secret).tone">{{ secretBadge(secret).text }}</span>
              </div>
              <p class="break-all text-muted-foreground">
                Mounted at <code class="font-mono text-foreground">{{ secret.mountPath }}</code>
                <span v-if="formatTimestamp(secret.updatedAt)"> · Updated {{ formatTimestamp(secret.updatedAt) }}</span>
              </p>
            </div>
            <div v-if="secret.managed !== false" class="flex shrink-0 flex-wrap items-center gap-1.5">
              <Button variant="outline" size="sm" :disabled="busy" @click="openRotate(secret)">
                <RotateCw aria-hidden="true" /> Rotate
              </Button>
              <Button v-if="confirmingRemoveName !== secret.name" variant="ghost" size="sm" class="text-red-300" :disabled="busy"
                @click="openRemoveSecret(secret)">
                Remove
              </Button>
            </div>
          </div>

          <form v-if="secret.managed !== false && rotatingSecretName === secret.name" :aria-label="`Rotate secret ${secret.name}`"
            class="space-y-2.5 rounded-md border border-border bg-muted/30 p-3" @submit.prevent="submitRotate(secret)">
            <p class="text-xs text-muted-foreground">
              Creates a new version and rolls tasks to update <code class="font-mono">{{ secret.mountPath }}</code>.
            </p>
            <p v-if="isRotateStale(secret)" role="alert" class="text-xs text-amber-300">
              This secret changed while the form was open. Cancel and reopen Rotate to update the latest version.
            </p>
            <p v-else-if="isRotateVersionStale(secret)" role="status" class="flex flex-wrap items-center gap-2 text-xs text-amber-300">
              <span>The application changed while this form was open.</span>
              <button type="button" class="underline hover:text-foreground" :disabled="busy" @click="acknowledgeLatestRotateVersion">
                Use latest version
              </button>
            </p>
            <div class="space-y-1.5">
              <div class="flex items-center justify-between gap-2">
                <Label :for="`rotate-secret-${secret.name}`">New secret value</Label>
                <button type="button" class="text-xs text-muted-foreground underline hover:text-foreground" :disabled="busy"
                  @click="rotateMultiline = !rotateMultiline">
                  {{ rotateMultiline ? 'Use single-line masked input' : 'Use multiline input' }}
                </button>
              </div>
              <textarea v-if="rotateMultiline" :id="`rotate-secret-${secret.name}`" v-model="rotateValue" rows="4" required
                autocomplete="off" spellcheck="false" :disabled="busy || isRotateStale(secret)"
                class="w-full rounded-md border border-input bg-background px-3 py-2 font-mono text-xs text-foreground shadow-xs outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50 disabled:opacity-60"
                placeholder="Paste replacement secret value" />
              <Input v-else :id="`rotate-secret-${secret.name}`" v-model="rotateValue" type="password" autocomplete="new-password" required
                :disabled="busy || isRotateStale(secret)" placeholder="Enter replacement secret value" />
            </div>
            <p v-if="rotateError" role="alert" class="text-sm text-red-300">{{ rotateError }}</p>
            <div class="flex flex-wrap items-center gap-2">
              <Button type="submit" size="sm" :disabled="busy || isRotateStale(secret)">{{ rotating ? 'Rotating…' : 'Apply rotation' }}</Button>
              <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="cancelRotate">Cancel</Button>
            </div>
          </form>

          <div v-if="secret.managed !== false && confirmingRemoveName === secret.name" class="space-y-1.5 pt-1">
            <p v-if="isRemoveStale(secret)" role="alert" class="text-xs text-amber-300">
              This secret changed while confirmation was open. Cancel and confirm removal again.
            </p>
            <p v-else-if="isRemoveVersionStale(secret)" role="status" class="flex flex-wrap items-center gap-2 text-xs text-amber-300">
              <span>The application changed while confirmation was open.</span>
              <button type="button" class="underline hover:text-foreground" :disabled="busy" @click="acknowledgeLatestRemoveVersion">
                Use latest version
              </button>
            </p>
            <div class="flex flex-wrap items-center gap-2">
              <p class="text-xs text-muted-foreground">Remove secret <code class="font-mono">{{ secret.name }}</code> and redeploy?</p>
              <Button variant="outline" size="sm" class="text-red-300" :disabled="busy || isRemoveStale(secret)" @click="confirmRemoveSecret(secret)">
                {{ removingSecretName === secret.name ? 'Removing…' : 'Confirm secret removal' }}
              </Button>
              <Button variant="ghost" size="sm" :disabled="busy" @click="cancelRemoveSecret">Cancel</Button>
            </div>
          </div>
        </li>

        <li v-for="secret in removedActiveSecrets" :key="`removed-secret-${secret.secretId}-${secret.name}-${secret.target}`" class="flex flex-wrap items-center justify-between gap-2 bg-muted/20 px-3 py-2 text-muted-foreground">
          <span class="font-mono line-through">{{ secret.name }} v{{ secret.version }} ({{ secret.mountPath }})</span>
          <span class="text-amber-300">Removing on rollout</span>
        </li>
      </ul>
      <p v-else class="text-xs text-muted-foreground">No secrets attached.</p>

      <p class="text-xs text-muted-foreground">
        Read secrets from disk at <code class="font-mono">/run/secrets/&lt;target&gt;</code> (for example, point a <code class="font-mono">*_FILE</code> environment variable at that path or load <code class="font-mono">/run/secrets</code> at startup).
      </p>
    </div>
  </section>
</template>
