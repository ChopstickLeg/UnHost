<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { AlertTriangle, HardDrive, Plus, Trash2 } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import type { Application } from '@/lib/applications'
import type { ClusterNode } from '@/lib/cluster'
import type { SwarmTarget } from '@/lib/target'
import {
  updateApplicationVolumes,
  type SwarmVolume,
  type VolumeMountInput,
} from '@/lib/volumes'

const props = defineProps<{
  swarmId: SwarmTarget
  application: Application
  nodes: ClusterNode[]
  volumes: SwarmVolume[]
  disabled?: boolean
}>()

const emit = defineEmits<{ updated: [] }>()

interface DraftVolumeRow {
  id: number
  volumeName: string
  mountPath: string
  readOnly: boolean
}

let nextRowId = 1

const editing = ref(false)
const editVersion = ref<number | null>(null)
const draftStorageNodeId = ref('')
const draftRows = ref<DraftVolumeRow[]>([])
const relocationConfirmed = ref(false)
const saving = ref(false)
const saveError = ref('')

const storage = computed(() => props.application.storage ?? null)
const mountedVolumes = computed(() => storage.value?.volumes ?? [])
const busy = computed(() => Boolean(props.disabled) || saving.value)

const isChangingPinnedNode = computed(() => {
  const existingNodeId = storage.value?.storageNodeId
  const hasAnyRows = draftRows.value.some(row => row.volumeName.trim() || row.mountPath.trim())
  return Boolean(existingNodeId && hasAnyRows && draftStorageNodeId.value && draftStorageNodeId.value !== existingNodeId)
})

const availableAttachableVolumes = computed(() =>
  props.volumes.filter(v =>
    v.attachedServiceId === null || v.attachedServiceId === props.application.id,
  ),
)

const draftHasWritable = computed(() =>
  draftRows.value.some(row => (row.volumeName.trim() || row.mountPath.trim()) && !row.readOnly),
)

const nodeStatusTone = computed(() => {
  const status = storage.value?.storageNodeStatus
  if (status === 'ready') return 'border-emerald-500/30 text-emerald-300'
  if (status === 'missing' || status === 'unavailable' || status === 'unpinned') return 'border-red-500/40 text-red-300'
  if (status === 'drained' || status === 'paused') return 'border-amber-500/40 text-amber-300'
  return 'border-border text-muted-foreground'
})

const storageNodeDisplay = computed(() => {
  const s = storage.value
  if (!s?.storageNodeId) return null
  return s.storageNodeHostname && s.storageNodeHostname !== s.storageNodeId
    ? `${s.storageNodeHostname} (${s.storageNodeId})`
    : s.storageNodeId
})

function defaultNodeId(): string {
  const existing = storage.value?.storageNodeId
  if (existing) return existing
  const readyActive = props.nodes.find(
    n => n.readiness.toLowerCase() === 'ready' && n.availability.toLowerCase() === 'active',
  )
  return readyActive?.id ?? props.nodes[0]?.id ?? ''
}

function openEditor() {
  saveError.value = ''
  relocationConfirmed.value = false
  editVersion.value = props.application.version ?? null
  draftStorageNodeId.value = defaultNodeId()
  draftRows.value = mountedVolumes.value.length > 0
    ? mountedVolumes.value.map(v => ({
        id: nextRowId++,
        volumeName: v.volumeName,
        mountPath: v.mountPath,
        readOnly: v.readOnly,
      }))
    : [{ id: nextRowId++, volumeName: '', mountPath: '/data', readOnly: false }]
  editing.value = true
}

function cancelEditor() {
  editing.value = false
  editVersion.value = null
  relocationConfirmed.value = false
  saveError.value = ''
}

function addRow() {
  draftRows.value.push({ id: nextRowId++, volumeName: '', mountPath: '', readOnly: false })
  if (!draftStorageNodeId.value) {
    draftStorageNodeId.value = defaultNodeId()
  }
}

function removeRow(id: number) {
  draftRows.value = draftRows.value.filter(row => row.id !== id)
}

function onVolumeNameChanged(row: DraftVolumeRow) {
  const match = availableAttachableVolumes.value.find(v => v.name === row.volumeName.trim())
  if (match?.storageNodeId && props.nodes.some(n => n.id === match.storageNodeId)) {
    if (!draftStorageNodeId.value || draftRows.value.length === 1) {
      draftStorageNodeId.value = match.storageNodeId
    }
  }
}

async function saveStorage() {
  if (busy.value) return
  saveError.value = ''

  const version = editVersion.value ?? props.application.version
  if (version === null || version === undefined) {
    saveError.value = 'Refresh the application before updating its storage volumes.'
    return
  }

  const normalized: VolumeMountInput[] = []
  const seenNames = new Set<string>()
  const seenPaths = new Set<string>()
  for (const row of draftRows.value) {
    const volumeName = row.volumeName.trim()
    const mountPath = row.mountPath.trim()
    if (!volumeName && !mountPath) continue
    if (!volumeName || !mountPath) {
      saveError.value = 'Every volume mount requires both a named volume and a container mount path.'
      return
    }
    if (seenNames.has(volumeName)) {
      saveError.value = `Volume '${volumeName}' is listed more than once.`
      return
    }
    if (seenPaths.has(mountPath)) {
      saveError.value = `Mount path '${mountPath}' is used more than once.`
      return
    }
    seenNames.add(volumeName)
    seenPaths.add(mountPath)
    normalized.push({ volumeName, mountPath, readOnly: row.readOnly })
  }

  if (normalized.length > 0 && !draftStorageNodeId.value) {
    saveError.value = 'Select the Swarm node holding the volume data.'
    return
  }

  if (isChangingPinnedNode.value && !relocationConfirmed.value) {
    saveError.value = 'Confirm that the named volume data has been restored onto the new storage node before relocating this application.'
    return
  }

  saving.value = true
  try {
    await updateApplicationVolumes(
      props.swarmId,
      props.application.id,
      version,
      normalized.length > 0 ? draftStorageNodeId.value : null,
      normalized,
    )
    editing.value = false
    editVersion.value = null
    emit('updated')
  } catch (cause) {
    saveError.value = cause instanceof Error ? cause.message : 'UnHost could not update application volumes.'
  } finally {
    saving.value = false
  }
}

watch(draftStorageNodeId, () => {
  relocationConfirmed.value = false
})

watch(() => props.application.id, () => {
  editing.value = false
  editVersion.value = null
  relocationConfirmed.value = false
  saveError.value = ''
})
</script>

<template>
  <section aria-labelledby="application-storage-heading" class="space-y-3 border-t border-border pt-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex flex-wrap items-center gap-2">
        <HardDrive class="size-4 text-muted-foreground" aria-hidden="true" />
        <h4 id="application-storage-heading" class="text-sm font-semibold">Local storage volumes</h4>
        <span
          v-if="storage?.singleWriterEnforced"
          class="rounded-full border border-border bg-muted/50 px-2 py-0.5 text-xs text-muted-foreground"
        >
          Single writer · {{ storage.updateOrder ?? 'stop-first' }}
        </span>
      </div>
      <Button
        v-if="!editing"
        variant="outline"
        size="sm"
        :disabled="busy"
        @click="openEditor"
      >
        {{ mountedVolumes.length ? 'Edit volumes & node' : 'Attach volume' }}
      </Button>
    </div>

    <div
      v-if="storage?.waitingReason"
      role="alert"
      class="flex items-start gap-2.5 rounded-lg border border-amber-500/40 bg-amber-500/10 p-3 text-sm text-amber-200"
    >
      <AlertTriangle class="mt-0.5 size-4 shrink-0 text-amber-300" aria-hidden="true" />
      <p class="break-words">{{ storage.waitingReason }}</p>
    </div>

    <div v-if="!editing" class="space-y-3">
      <template v-if="mountedVolumes.length">
        <div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs">
          <span class="text-muted-foreground">Storage node:</span>
          <span class="font-mono text-foreground">{{ storageNodeDisplay ?? 'Unpinned' }}</span>
          <span
            v-if="storage?.storageNodeStatus"
            class="rounded-full border px-2 py-0.5 capitalize"
            :class="nodeStatusTone"
          >
            {{ storage.storageNodeStatus }}
          </span>
        </div>
        <ul aria-label="Attached volumes" class="divide-y divide-border rounded-lg border border-border bg-muted/20 text-xs">
          <li
            v-for="mount in mountedVolumes"
            :key="mount.mountPath"
            class="flex flex-wrap items-center justify-between gap-2 px-3 py-2"
          >
            <div class="min-w-0 space-y-0.5">
              <p class="font-mono font-medium text-foreground break-all">{{ mount.volumeName }}</p>
              <p class="font-mono text-muted-foreground break-all">Mount path: {{ mount.mountPath }}</p>
            </div>
            <span class="rounded-full border border-border px-2 py-0.5 text-muted-foreground">
              {{ mount.readOnly ? 'Read-only' : 'Read-write' }}
            </span>
          </li>
        </ul>
      </template>
      <p v-else class="text-xs text-muted-foreground">
        No local named volumes attached. Attach one or more Docker named volumes pinned to a Swarm storage node to persist data across task replacements and app removal.
      </p>
    </div>

    <form v-else aria-label="Configure application storage volumes" class="space-y-4 rounded-lg border border-border bg-muted/20 p-4" @submit.prevent="saveStorage">
      <div class="space-y-1.5">
        <Label for="app-storage-node" class="text-xs">Storage node (hard placement constraint)</Label>
        <select
          id="app-storage-node"
          v-model="draftStorageNodeId"
          :disabled="busy || draftRows.length === 0"
          class="h-9 w-full rounded-md border border-input bg-background px-3 py-1 text-sm text-foreground shadow-xs outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50 disabled:opacity-60"
        >
          <option value="">Select a Swarm node…</option>
          <option v-for="node in nodes" :key="node.id" :value="node.id">
            {{ node.hostname }} ({{ node.role }} · {{ node.readiness }} / {{ node.availability }})
          </option>
          <option
            v-if="draftStorageNodeId && !nodes.some(n => n.id === draftStorageNodeId)"
            :value="draftStorageNodeId"
          >
            {{ storage?.storageNodeHostname ? `${storage.storageNodeHostname} (${draftStorageNodeId}) — missing` : `${draftStorageNodeId} — missing` }}
          </option>
        </select>
        <p class="text-xs text-muted-foreground">
          All named volumes on this application share this storage node so Swarm never starts a task with an empty volume elsewhere.
        </p>
      </div>

      <div class="space-y-2">
        <div class="flex items-center justify-between gap-2">
          <span class="text-xs font-medium">Named volumes</span>
          <Button type="button" variant="outline" size="sm" :disabled="busy" @click="addRow">
            <Plus aria-hidden="true" /> Add volume
          </Button>
        </div>

        <datalist :id="`existing-volumes-${application.id}`">
          <option v-for="vol in availableAttachableVolumes" :key="vol.name" :value="vol.name">
            {{ vol.storageNodeHostname ? `${vol.name} (${vol.storageNodeHostname})` : vol.name }}
          </option>
        </datalist>

        <div
          v-for="(row, index) in draftRows"
          :key="row.id"
          class="grid gap-2 rounded-md border border-border/70 bg-background/40 p-3 sm:grid-cols-[minmax(0,1fr)_minmax(0,1fr)_auto_auto] sm:items-end"
        >
          <div class="space-y-1">
            <Label :for="`app-vol-name-${row.id}`" class="text-xs">Named volume</Label>
            <Input
              :id="`app-vol-name-${row.id}`"
              v-model="row.volumeName"
              :list="`existing-volumes-${application.id}`"
              class="font-mono text-xs"
              placeholder="app-data"
              :disabled="busy"
              @change="onVolumeNameChanged(row)"
            />
          </div>
          <div class="space-y-1">
            <Label :for="`app-vol-path-${row.id}`" class="text-xs">Container mount path</Label>
            <Input
              :id="`app-vol-path-${row.id}`"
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
            :aria-label="`Remove volume ${row.volumeName || index + 1}`"
            :disabled="busy"
            @click="removeRow(row.id)"
          >
            <Trash2 aria-hidden="true" />
          </Button>
        </div>

        <p v-if="draftRows.length === 0" class="text-xs text-muted-foreground">
          Saving with no volumes detaches storage from this application and keeps all volume data intact on the storage node.
        </p>
        <p v-else-if="draftHasWritable" class="text-xs text-muted-foreground">
          Writable local volumes enforce at most 1 replica and stop-first rollouts.
        </p>
      </div>

      <div
        v-if="isChangingPinnedNode"
        class="space-y-2 rounded-md border border-amber-500/40 bg-amber-500/10 p-3 text-xs text-amber-200"
      >
        <p class="font-medium">Relocating storage node</p>
        <p>
          Docker local volumes do not move automatically between nodes. Changing the storage node will mount volumes on the selected node and start empty if the data was not restored there first.
        </p>
        <label class="flex items-start gap-2 text-amber-100">
          <input
            id="confirm-storage-relocation"
            v-model="relocationConfirmed"
            type="checkbox"
            :disabled="busy"
            class="mt-0.5 rounded border-input"
          />
          <span>I have restored or prepared the volume data on the target storage node.</span>
        </label>
      </div>

      <p v-if="saveError" role="alert" class="text-sm text-red-300">{{ saveError }}</p>

      <div class="flex flex-wrap items-center gap-2">
        <Button type="submit" size="sm" :disabled="busy || (isChangingPinnedNode && !relocationConfirmed)">
          {{ saving ? 'Saving storage…' : 'Save storage volumes' }}
        </Button>
        <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="cancelEditor">
          Cancel
        </Button>
      </div>
    </form>
  </section>
</template>
