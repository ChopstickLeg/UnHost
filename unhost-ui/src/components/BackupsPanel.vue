<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import {
  Archive,
  CheckCircle2,
  Download,
  Pencil,
  Plus,
  RefreshCw,
  RotateCcw,
  Trash2,
  Upload,
} from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { getStatus } from '@/lib/auth'
import { session } from '@/lib/session'
import {
  createBackupLocation,
  deleteBackupLocation,
  exportBackupToLocation,
  formatBytes,
  listBackupLocations,
  listLocationSnapshots,
  restoreFromSavedLocation,
  testS3Connection,
  testSavedBackupLocation,
  updateBackupLocation,
  type BackupLocation,
  type BackupSnapshot,
} from '@/lib/backups'

const router = useRouter()

const locations = ref<BackupLocation[]>([])
const loading = ref(false)
const testing = ref(false)
const saving = ref(false)
const testingSavedId = ref<string | null>(null)
const removingId = ref<string | null>(null)
const confirmingId = ref<string | null>(null)
const exportingId = ref<string | null>(null)
const restoringId = ref<string | null>(null)
const loadingSnapshotsId = ref<string | null>(null)
const restarting = ref(false)

const listError = ref('')
const formError = ref('')
const formTestStatus = ref<{ ok: boolean; message: string; signature: string } | null>(null)
const statusById = ref<Record<string, { ok: boolean; message: string }>>({})

const formOpen = ref(false)
const editingId = ref<string | null>(null)
const editingOriginal = ref<{
  bucket: string
  region: string
  endpointUrl: string
  prefix: string
  accessKeyId: string
  forcePathStyle: boolean
} | null>(null)

const name = ref('')
const bucket = ref('')
const region = ref('us-east-1')
const endpointUrl = ref('')
const prefix = ref('')
const accessKeyId = ref('')
const secretAccessKey = ref('')
const forcePathStyle = ref(false)

// Inline export drawer state
const exportDrawerId = ref<string | null>(null)
const exportPassphrase = ref('')
const exportPassphraseConfirm = ref('')
const exportError = ref('')

// Inline snapshots & restore drawer state
const snapshotsDrawerId = ref<string | null>(null)
const snapshotsById = ref<Record<string, BackupSnapshot[]>>({})
const selectedSnapshotKey = ref('')
const restorePassphrase = ref('')
const restoreError = ref('')

const busy = computed(
  () =>
    testing.value ||
    saving.value ||
    testingSavedId.value !== null ||
    removingId.value !== null ||
    exportingId.value !== null ||
    restoringId.value !== null ||
    restarting.value,
)

const secretRequired = computed(() => {
  if (!editingId.value || !editingOriginal.value) return true
  const orig = editingOriginal.value
  return (
    bucket.value.trim() !== orig.bucket ||
    region.value.trim().toLowerCase() !== orig.region ||
    endpointUrl.value.trim() !== orig.endpointUrl ||
    accessKeyId.value.trim() !== orig.accessKeyId ||
    forcePathStyle.value !== orig.forcePathStyle
  )
})

const currentConnectionSignature = computed(() =>
  JSON.stringify([
    bucket.value.trim(),
    region.value.trim().toLowerCase(),
    endpointUrl.value.trim(),
    prefix.value.trim(),
    accessKeyId.value.trim(),
    secretAccessKey.value,
    forcePathStyle.value,
  ]),
)

const formConnectionTestedOk = computed(
  () =>
    formTestStatus.value !== null &&
    formTestStatus.value.ok &&
    formTestStatus.value.signature === currentConnectionSignature.value,
)

let active = true
let listController: AbortController | undefined

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function formatTimestamp(ms: number | null) {
  if (!ms) return 'Never'
  return new Date(ms).toLocaleString()
}

function formatIso(iso: string) {
  return new Date(iso).toLocaleString()
}

function resetForm() {
  editingId.value = null
  editingOriginal.value = null
  name.value = ''
  bucket.value = ''
  region.value = 'us-east-1'
  endpointUrl.value = ''
  prefix.value = ''
  accessKeyId.value = ''
  secretAccessKey.value = ''
  forcePathStyle.value = false
  formError.value = ''
  formTestStatus.value = null
}

function openCreate() {
  resetForm()
  formOpen.value = true
}

function openEdit(location: BackupLocation) {
  editingId.value = location.id
  editingOriginal.value = {
    bucket: location.bucket,
    region: location.region,
    endpointUrl: location.endpointUrl ?? '',
    prefix: location.prefix ?? '',
    accessKeyId: location.accessKeyId,
    forcePathStyle: location.forcePathStyle,
  }
  name.value = location.name
  bucket.value = location.bucket
  region.value = location.region
  endpointUrl.value = location.endpointUrl ?? ''
  prefix.value = location.prefix ?? ''
  accessKeyId.value = location.accessKeyId
  secretAccessKey.value = ''
  forcePathStyle.value = location.forcePathStyle
  formError.value = ''
  formTestStatus.value = null
  formOpen.value = true
}

function closeForm() {
  formOpen.value = false
  resetForm()
}

function openExportDrawer(location: BackupLocation) {
  snapshotsDrawerId.value = null
  exportDrawerId.value = exportDrawerId.value === location.id ? null : location.id
  exportPassphrase.value = ''
  exportPassphraseConfirm.value = ''
  exportError.value = ''
}

async function openSnapshotsDrawer(location: BackupLocation) {
  exportDrawerId.value = null
  if (snapshotsDrawerId.value === location.id) {
    snapshotsDrawerId.value = null
    return
  }
  snapshotsDrawerId.value = location.id
  selectedSnapshotKey.value = ''
  restorePassphrase.value = ''
  restoreError.value = ''
  await loadSnapshots(location.id)
}

async function loadSnapshots(locationId: string) {
  loadingSnapshotsId.value = locationId
  restoreError.value = ''
  try {
    const items = await listLocationSnapshots(locationId)
    if (!active) return
    snapshotsById.value = { ...snapshotsById.value, [locationId]: items }
    selectedSnapshotKey.value = items[0]?.key ?? ''
  } catch (cause) {
    if (active) restoreError.value = errorMessage(cause)
  } finally {
    if (loadingSnapshotsId.value === locationId) loadingSnapshotsId.value = null
  }
}

async function refresh() {
  listController?.abort()
  const controller = new AbortController()
  listController = controller
  loading.value = true
  listError.value = ''
  try {
    const items = await listBackupLocations(controller.signal)
    if (controller.signal.aborted || !active) return
    locations.value = items
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      listError.value = errorMessage(cause)
    }
  } finally {
    if (listController === controller) loading.value = false
  }
}

async function testFormConnection() {
  if (busy.value) return
  formError.value = ''
  formTestStatus.value = null

  const trimmedBucket = bucket.value.trim()
  const trimmedRegion = region.value.trim()
  const trimmedAccessKey = accessKeyId.value.trim()
  if (!trimmedBucket || !trimmedRegion || !trimmedAccessKey) {
    formError.value = 'Enter the S3 bucket, region, and access key ID before testing.'
    return
  }

  const signature = currentConnectionSignature.value
  testing.value = true
  try {
    let result
    if (editingId.value && !secretAccessKey.value && !secretRequired.value) {
      const currentPrefix = prefix.value.trim()
      const origPrefix = editingOriginal.value?.prefix ?? ''
      result = await testSavedBackupLocation(
        editingId.value,
        currentPrefix !== origPrefix ? currentPrefix : undefined,
      )
    } else {
      if (!secretAccessKey.value) {
        formError.value = 'Enter the secret access key to test this S3 connection.'
        return
      }
      result = await testS3Connection({
        bucket: trimmedBucket,
        region: trimmedRegion,
        endpointUrl: endpointUrl.value.trim() || null,
        prefix: prefix.value.trim() || null,
        accessKeyId: trimmedAccessKey,
        secretAccessKey: secretAccessKey.value,
        forcePathStyle: forcePathStyle.value,
      })
    }
    if (!active) return
    formTestStatus.value = { ok: result.valid, message: result.message, signature }
  } catch (cause) {
    if (active) {
      formTestStatus.value = { ok: false, message: errorMessage(cause), signature }
    }
  } finally {
    testing.value = false
  }
}

async function submit() {
  if (busy.value) return
  formError.value = ''

  const trimmedName = name.value.trim()
  const trimmedBucket = bucket.value.trim()
  const trimmedRegion = region.value.trim()
  const trimmedAccessKey = accessKeyId.value.trim()
  const trimmedEndpoint = endpointUrl.value.trim() || null
  const trimmedPrefix = prefix.value.trim() || null

  if (!trimmedName || !trimmedBucket || !trimmedRegion || !trimmedAccessKey) {
    formError.value = 'Enter a name, S3 bucket, region, and access key ID.'
    return
  }
  if (secretRequired.value && !secretAccessKey.value) {
    formError.value = editingId.value
      ? 'Re-enter the secret access key when changing the bucket, region, endpoint URL, access key ID, or path-style setting.'
      : 'Enter the S3 secret access key.'
    return
  }

  saving.value = true
  try {
    if (editingId.value) {
      const updated = await updateBackupLocation(editingId.value, {
        name: trimmedName,
        bucket: trimmedBucket,
        region: trimmedRegion,
        endpointUrl: trimmedEndpoint,
        prefix: trimmedPrefix,
        accessKeyId: trimmedAccessKey,
        forcePathStyle: forcePathStyle.value,
        ...(secretAccessKey.value ? { secretAccessKey: secretAccessKey.value } : {}),
      })
      if (!active) return
      statusById.value = {
        ...statusById.value,
        [updated.id]: {
          ok: true,
          message: updated.validationMessage ?? `Saved changes for ${updated.name}.`,
        },
      }
    } else {
      const created = await createBackupLocation({
        name: trimmedName,
        bucket: trimmedBucket,
        region: trimmedRegion,
        endpointUrl: trimmedEndpoint,
        prefix: trimmedPrefix,
        accessKeyId: trimmedAccessKey,
        secretAccessKey: secretAccessKey.value,
        forcePathStyle: forcePathStyle.value,
      })
      if (!active) return
      statusById.value = {
        ...statusById.value,
        [created.id]: {
          ok: true,
          message: created.validationMessage ?? `Saved S3 backup location ${created.name}.`,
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

async function testSaved(location: BackupLocation) {
  if (busy.value) return
  testingSavedId.value = location.id
  try {
    const result = await testSavedBackupLocation(location.id)
    if (!active) return
    statusById.value = {
      ...statusById.value,
      [location.id]: { ok: result.valid, message: result.message },
    }
  } catch (cause) {
    if (active) {
      statusById.value = {
        ...statusById.value,
        [location.id]: { ok: false, message: errorMessage(cause) },
      }
    }
  } finally {
    testingSavedId.value = null
  }
}

async function exportNow(location: BackupLocation) {
  if (busy.value) return
  exportError.value = ''
  if (exportPassphrase.value.length < 12) {
    exportError.value = 'Enter a backup passphrase of at least 12 characters.'
    return
  }
  if (exportPassphrase.value !== exportPassphraseConfirm.value) {
    exportError.value = 'The passphrases do not match.'
    return
  }

  exportingId.value = location.id
  try {
    const result = await exportBackupToLocation(location.id, exportPassphrase.value)
    if (!active) return
    exportDrawerId.value = null
    exportPassphrase.value = ''
    exportPassphraseConfirm.value = ''
    statusById.value = {
      ...statusById.value,
      [location.id]: {
        ok: true,
        message: `Uploaded encrypted backup ${result.fileName} (${formatBytes(result.sizeBytes)}) to ${location.bucket}.`,
      },
    }
    await refresh()
  } catch (cause) {
    if (active) exportError.value = errorMessage(cause)
  } finally {
    exportingId.value = null
  }
}

async function restoreSnapshot(location: BackupLocation) {
  if (busy.value) return
  restoreError.value = ''
  if (!selectedSnapshotKey.value) {
    restoreError.value = 'Select a backup snapshot to restore.'
    return
  }
  if (!restorePassphrase.value) {
    restoreError.value = 'Enter the backup encryption passphrase.'
    return
  }

  restoringId.value = location.id
  try {
    const previousInstanceId = await getStatus()
      .then((s) => s.instanceId)
      .catch(() => null)
    const result = await restoreFromSavedLocation(
      location.id,
      selectedSnapshotKey.value,
      restorePassphrase.value,
    )
    if (!active) return
    restorePassphrase.value = ''
    statusById.value = {
      ...statusById.value,
      [location.id]: { ok: true, message: result.message },
    }
    if (result.restartRequired) {
      restarting.value = true
      await waitForRestartAndRedirect(previousInstanceId)
    }
  } catch (cause) {
    if (active) restoreError.value = errorMessage(cause)
  } finally {
    restoringId.value = null
  }
}

async function waitForRestartAndRedirect(previousInstanceId: string | null) {
  const deadline = Date.now() + 60_000
  let sawDisconnect = false
  await new Promise((resolve) => setTimeout(resolve, 1200))
  while (active && Date.now() < deadline) {
    try {
      const status = await getStatus()
      const restarted =
        (previousInstanceId !== null &&
          status.instanceId !== null &&
          status.instanceId !== previousInstanceId) ||
        sawDisconnect
      if (status.setupComplete && restarted) {
        session.value = { kind: 'signed-out' }
        await router.replace({ name: 'login', query: { restored: '1' } })
        return
      }
    } catch {
      sawDisconnect = true
    }
    await new Promise((resolve) => setTimeout(resolve, 1000))
  }
  if (active) {
    restarting.value = false
    restoreError.value =
      'Restore was staged, but UnHost did not finish restarting within 60 seconds. Reload this page once the container finishes restarting.'
  }
}

async function remove(location: BackupLocation) {
  if (busy.value) return
  removingId.value = location.id
  try {
    await deleteBackupLocation(location.id)
    if (!active) return
    confirmingId.value = null
    if (editingId.value === location.id) closeForm()
    if (exportDrawerId.value === location.id) exportDrawerId.value = null
    if (snapshotsDrawerId.value === location.id) snapshotsDrawerId.value = null
    const nextStatus = { ...statusById.value }
    delete nextStatus[location.id]
    statusById.value = nextStatus
    await refresh()
  } catch (cause) {
    if (active) {
      statusById.value = {
        ...statusById.value,
        [location.id]: { ok: false, message: errorMessage(cause) },
      }
    }
  } finally {
    removingId.value = null
  }
}

onMounted(() => {
  void refresh()
})
onBeforeUnmount(() => {
  active = false
  listController?.abort()
})
</script>

<template>
  <section aria-labelledby="backups-heading" class="space-y-5">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 id="backups-heading" class="text-3xl font-semibold tracking-tight">Backups</h2>
        <p class="mt-1 text-sm text-muted-foreground">
          Connect S3-compatible storage to export encrypted control-plane backups (database, credential keys, and agent CA) and restore them onto a replacement host.
        </p>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button variant="outline" :disabled="loading || busy" @click="refresh">
          <RefreshCw aria-hidden="true" /> Refresh locations
        </Button>
        <Button v-if="!formOpen" :disabled="busy" @click="openCreate">
          <Plus aria-hidden="true" /> Add S3 location
        </Button>
      </div>
    </div>

    <div
      v-if="restarting"
      role="status"
      class="rounded-xl border border-emerald-500/40 bg-emerald-500/10 p-4 text-sm text-emerald-200"
    >
      Backup verified and staged. Waiting for UnHost to restart with the restored control plane…
    </div>

    <div v-if="formOpen" id="backup-location-form-panel" class="rounded-xl border border-border bg-card p-5">
      <h3 class="mb-4 text-lg font-semibold">
        {{ editingId ? 'Edit S3 backup location' : 'Add S3 backup location' }}
      </h3>
      <form
        :aria-label="editingId ? 'Edit S3 backup location' : 'Add S3 backup location'"
        class="space-y-4"
        @submit.prevent="submit"
      >
        <div class="grid gap-4 sm:grid-cols-2">
          <div class="space-y-2">
            <Label for="backup-name">Name</Label>
            <Input
              id="backup-name"
              v-model="name"
              placeholder="Primary S3 Backups"
              required
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="backup-bucket">Bucket</Label>
            <Input
              id="backup-bucket"
              v-model="bucket"
              class="font-mono"
              placeholder="unhost-backups"
              required
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="backup-region">Region</Label>
            <Input
              id="backup-region"
              v-model="region"
              class="font-mono"
              placeholder="us-east-1"
              required
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="backup-endpoint">Endpoint URL (optional)</Label>
            <Input
              id="backup-endpoint"
              v-model="endpointUrl"
              class="font-mono"
              placeholder="Leave blank for AWS S3, or https://s3.example.com"
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="backup-prefix">Key prefix (optional)</Label>
            <Input
              id="backup-prefix"
              v-model="prefix"
              class="font-mono"
              placeholder="control-plane/prod"
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="backup-access-key">Access key ID</Label>
            <Input
              id="backup-access-key"
              v-model="accessKeyId"
              class="font-mono"
              autocomplete="off"
              placeholder="AKIA..."
              required
              :disabled="busy"
            />
          </div>
          <div class="space-y-2 sm:col-span-2">
            <Label for="backup-secret-key">Secret access key</Label>
            <Input
              id="backup-secret-key"
              v-model="secretAccessKey"
              type="password"
              autocomplete="new-password"
              :placeholder="secretRequired ? 'Enter secret access key' : 'Leave blank to keep stored secret key'"
              :required="secretRequired"
              :disabled="busy"
            />
          </div>
        </div>

        <label class="flex items-center gap-2 text-sm text-muted-foreground">
          <input
            id="backup-path-style"
            v-model="forcePathStyle"
            type="checkbox"
            class="size-4 rounded border-border"
            :disabled="busy"
          />
          Use path-style S3 URLs (recommended for MinIO, Garage, and self-hosted S3-compatible endpoints)
        </label>

        <p class="text-xs text-muted-foreground">
          UnHost tests list and write access to the bucket before saving. Secret access keys are encrypted at rest and never shown again.
        </p>

        <p
          v-if="formTestStatus"
          :role="formTestStatus.ok ? 'status' : 'alert'"
          class="text-sm"
          :class="formTestStatus.ok ? 'text-emerald-400' : 'text-red-300'"
        >
          {{ formTestStatus.message }}
        </p>
        <p v-if="formError" role="alert" class="text-sm text-red-300">{{ formError }}</p>

        <div class="flex flex-wrap items-center gap-2">
          <Button type="button" variant="outline" :disabled="busy" @click="testFormConnection">
            <CheckCircle2 aria-hidden="true" />
            {{ testing ? 'Testing connection…' : 'Test connection' }}
          </Button>
          <Button type="submit" :disabled="busy">
            {{
              saving
                ? 'Validating and saving…'
                : editingId
                  ? 'Save changes'
                  : formConnectionTestedOk
                    ? 'Add verified location'
                    : 'Validate and save location'
            }}
          </Button>
          <Button type="button" variant="ghost" :disabled="busy" @click="closeForm">Cancel</Button>
        </div>
      </form>
    </div>

    <p v-if="listError" role="alert" class="text-sm text-red-300">{{ listError }}</p>
    <p v-if="loading && !locations.length" role="status" class="text-sm text-muted-foreground">
      Loading backup locations…
    </p>
    <p v-else-if="!locations.length && !listError && !formOpen" class="text-sm text-muted-foreground">
      No S3 backup locations configured yet. Add an S3 location to export encrypted control-plane backups.
    </p>

    <ul
      v-if="locations.length"
      aria-label="Saved S3 backup locations"
      class="divide-y divide-border overflow-hidden rounded-xl border border-border bg-card"
    >
      <li v-for="location in locations" :key="location.id" class="space-y-3 px-5 py-4">
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div class="min-w-0 space-y-1">
            <div class="flex flex-wrap items-center gap-2">
              <Archive class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
              <span class="truncate font-medium">{{ location.name }}</span>
              <span
                v-if="location.forcePathStyle"
                class="rounded bg-muted px-1.5 py-0.5 text-[11px] font-medium text-muted-foreground"
              >
                path-style
              </span>
            </div>
            <p class="text-xs text-muted-foreground">
              Bucket: <span class="font-mono">{{ location.bucket }}</span>
              · Region: <span class="font-mono">{{ location.region }}</span>
              <template v-if="location.endpointUrl">
                · Endpoint: <span class="font-mono">{{ location.endpointUrl }}</span>
              </template>
              <template v-if="location.prefix">
                · Prefix: <span class="font-mono">{{ location.prefix }}</span>
              </template>
            </p>
            <p class="text-xs text-muted-foreground">
              Access key: <span class="font-mono">{{ location.accessKeyId }}</span>
              · Last backup: {{ formatTimestamp(location.lastBackupAt) }}
            </p>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <Button size="sm" :disabled="busy" @click="openExportDrawer(location)">
              <Upload aria-hidden="true" /> Back up now
            </Button>
            <Button variant="outline" size="sm" :disabled="busy" @click="openSnapshotsDrawer(location)">
              <Download aria-hidden="true" /> Snapshots
            </Button>
            <Button variant="outline" size="sm" :disabled="busy" @click="testSaved(location)">
              <CheckCircle2 aria-hidden="true" />
              {{ testingSavedId === location.id ? 'Testing…' : 'Test' }}
            </Button>
            <Button variant="outline" size="sm" :disabled="busy" @click="openEdit(location)">
              <Pencil aria-hidden="true" /> Edit
            </Button>
            <Button
              v-if="confirmingId !== location.id"
              variant="ghost"
              size="sm"
              class="text-red-300"
              :disabled="busy"
              @click="confirmingId = location.id"
            >
              <Trash2 aria-hidden="true" /> Remove
            </Button>
          </div>
        </div>

        <!-- Export encrypted backup drawer -->
        <form
          v-if="exportDrawerId === location.id"
          aria-label="Export encrypted backup"
          class="space-y-3 rounded-lg border border-border bg-background/50 p-4"
          @submit.prevent="exportNow(location)"
        >
          <p class="text-sm font-medium">Export encrypted control-plane backup to {{ location.name }}</p>
          <p class="text-xs text-muted-foreground">
            Choose an encryption passphrase (at least 12 characters). UnHost never stores this passphrase—keep it in a password manager separate from your S3 bucket so you can restore onto a replacement host.
          </p>
          <div class="grid gap-3 sm:grid-cols-2">
            <div class="space-y-1.5">
              <Label :for="`export-passphrase-${location.id}`">Backup passphrase</Label>
              <Input
                :id="`export-passphrase-${location.id}`"
                v-model="exportPassphrase"
                type="password"
                autocomplete="new-password"
                minlength="12"
                required
                :disabled="busy"
              />
            </div>
            <div class="space-y-1.5">
              <Label :for="`export-passphrase-confirm-${location.id}`">Confirm passphrase</Label>
              <Input
                :id="`export-passphrase-confirm-${location.id}`"
                v-model="exportPassphraseConfirm"
                type="password"
                autocomplete="new-password"
                minlength="12"
                required
                :disabled="busy"
              />
            </div>
          </div>
          <p v-if="exportError" role="alert" class="text-sm text-red-300">{{ exportError }}</p>
          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" size="sm" :disabled="busy">
              {{ exportingId === location.id ? 'Encrypting and uploading…' : 'Upload encrypted backup' }}
            </Button>
            <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="exportDrawerId = null">
              Cancel
            </Button>
          </div>
        </form>

        <!-- Snapshots & restore drawer -->
        <div
          v-if="snapshotsDrawerId === location.id"
          class="space-y-3 rounded-lg border border-border bg-background/50 p-4"
        >
          <div class="flex flex-wrap items-center justify-between gap-2">
            <p class="text-sm font-medium">Snapshots in {{ location.bucket }}</p>
            <Button
              variant="outline"
              size="sm"
              :disabled="loadingSnapshotsId === location.id || busy"
              @click="loadSnapshots(location.id)"
            >
              <RefreshCw aria-hidden="true" /> Refresh snapshots
            </Button>
          </div>

          <p v-if="loadingSnapshotsId === location.id" role="status" class="text-xs text-muted-foreground">
            Loading snapshots…
          </p>
          <p
            v-else-if="!(snapshotsById[location.id]?.length) && !restoreError"
            class="text-xs text-muted-foreground"
          >
            No encrypted backups (.uhbk) found in this location yet.
          </p>

          <form
            v-else-if="snapshotsById[location.id]?.length"
            aria-label="Restore backup snapshot"
            class="space-y-3"
            @submit.prevent="restoreSnapshot(location)"
          >
            <ul class="divide-y divide-border rounded-md border border-border">
              <li
                v-for="snapshot in snapshotsById[location.id]"
                :key="snapshot.key"
                class="flex items-center justify-between gap-3 px-3 py-2 text-xs"
              >
                <label class="flex min-w-0 cursor-pointer items-center gap-2">
                  <input
                    v-model="selectedSnapshotKey"
                    type="radio"
                    name="snapshot-key"
                    :value="snapshot.key"
                    :disabled="busy"
                  />
                  <span class="truncate font-mono">{{ snapshot.fileName }}</span>
                </label>
                <span class="shrink-0 text-muted-foreground">
                  {{ formatBytes(snapshot.sizeBytes) }} · {{ formatIso(snapshot.lastModifiedUtc) }}
                </span>
              </li>
            </ul>

            <div class="space-y-1.5">
              <Label :for="`restore-passphrase-${location.id}`">Backup passphrase</Label>
              <Input
                :id="`restore-passphrase-${location.id}`"
                v-model="restorePassphrase"
                type="password"
                autocomplete="off"
                placeholder="Enter the passphrase used when creating this backup"
                required
                :disabled="busy"
              />
            </div>

            <p class="text-xs text-amber-300">
              Restoring replaces this control plane’s database, encryption keys, and agent CA, then restarts UnHost. Running Swarm services and Caddy routes stay up.
            </p>

            <div class="flex flex-wrap items-center gap-2">
              <Button type="submit" variant="outline" size="sm" :disabled="busy">
                <RotateCcw aria-hidden="true" />
                {{ restoringId === location.id ? 'Verifying and staging restore…' : 'Restore selected backup' }}
              </Button>
              <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="snapshotsDrawerId = null">
                Close
              </Button>
            </div>
          </form>

          <p v-if="restoreError" role="alert" class="text-sm text-red-300">{{ restoreError }}</p>
        </div>

        <!-- Remove confirmation -->
        <div v-if="confirmingId === location.id" class="flex flex-wrap items-center gap-2 border-t border-border pt-3">
          <p class="text-sm text-muted-foreground">
            Remove backup location {{ location.name }}? Existing backups in S3 will not be deleted.
          </p>
          <Button
            variant="outline"
            size="sm"
            class="text-red-300"
            :disabled="busy"
            @click="remove(location)"
          >
            {{ removingId === location.id ? 'Removing…' : 'Confirm removal' }}
          </Button>
          <Button variant="ghost" size="sm" :disabled="busy" @click="confirmingId = null">Cancel</Button>
        </div>

        <p
          v-if="statusById[location.id]"
          :role="statusById[location.id]?.ok ? 'status' : 'alert'"
          class="text-sm"
          :class="statusById[location.id]?.ok ? 'text-emerald-400' : 'text-red-300'"
        >
          {{ statusById[location.id]?.message }}
        </p>
      </li>
    </ul>
  </section>
</template>
