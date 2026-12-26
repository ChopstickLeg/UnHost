<script setup lang="ts">
import { computed, ref } from 'vue'
import { HardDrive, Plus, Trash2 } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import type { ClusterNode } from '@/lib/cluster'
import type { SwarmTarget } from '@/lib/target'
import {
  createSwarmVolume,
  removeSwarmVolume,
  type SwarmVolume,
} from '@/lib/volumes'

const props = defineProps<{
  swarmId: SwarmTarget
  nodes: ClusterNode[]
  volumes: SwarmVolume[]
  loading?: boolean
  error?: string
  disabled?: boolean
}>()

const emit = defineEmits<{ updated: [] }>()

const createOpen = ref(false)
const newVolumeName = ref('')
const newVolumeNodeId = ref('')
const creating = ref(false)
const createError = ref('')

const confirmingVolume = ref<string | null>(null)
const deletingVolume = ref<string | null>(null)
const actionError = ref('')

const busy = computed(() => Boolean(props.disabled) || creating.value || deletingVolume.value !== null)
const detachedVolumes = computed(() => props.volumes.filter(v => !v.attachedServiceId))
const attachedVolumes = computed(() => props.volumes.filter(v => Boolean(v.attachedServiceId)))

function defaultNodeId(): string {
  const readyActive = props.nodes.find(
    n => n.readiness.toLowerCase() === 'ready' && n.availability.toLowerCase() === 'active',
  )
  return readyActive?.id ?? props.nodes[0]?.id ?? ''
}

function toggleCreate() {
  createOpen.value = !createOpen.value
  createError.value = ''
  if (createOpen.value && !newVolumeNodeId.value) {
    newVolumeNodeId.value = defaultNodeId()
  }
}

async function submitCreate() {
  if (busy.value) return
  createError.value = ''
  const trimmedName = newVolumeName.value.trim()
  if (!trimmedName || !newVolumeNodeId.value) {
    createError.value = 'Enter a Docker volume name and select its storage node.'
    return
  }

  creating.value = true
  try {
    await createSwarmVolume(props.swarmId, trimmedName, newVolumeNodeId.value)
    newVolumeName.value = ''
    createOpen.value = false
    emit('updated')
  } catch (cause) {
    createError.value = cause instanceof Error ? cause.message : 'UnHost could not create this volume.'
  } finally {
    creating.value = false
  }
}

async function confirmDelete(volume: SwarmVolume) {
  if (busy.value) return
  actionError.value = ''
  deletingVolume.value = volume.name
  try {
    await removeSwarmVolume(props.swarmId, volume.name, !volume.canDeleteViaApi)
    confirmingVolume.value = null
    emit('updated')
  } catch (cause) {
    actionError.value = cause instanceof Error ? cause.message : 'UnHost could not remove this volume.'
  } finally {
    deletingVolume.value = null
  }
}

function nodeLabel(volume: SwarmVolume) {
  if (!volume.storageNodeId) return 'Unknown node'
  return volume.storageNodeHostname && volume.storageNodeHostname !== volume.storageNodeId
    ? `${volume.storageNodeHostname} (${volume.storageNodeId})`
    : volume.storageNodeId
}
</script>

<template>
  <section aria-labelledby="cluster-volumes-heading" class="space-y-4 rounded-xl border border-border bg-card p-5">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div class="flex items-center gap-2">
        <HardDrive class="size-4 text-muted-foreground" aria-hidden="true" />
        <h3 id="cluster-volumes-heading" class="text-base font-semibold">Named volumes</h3>
        <span class="rounded-full border border-border px-2 py-0.5 text-xs text-muted-foreground tabular-nums">
          {{ detachedVolumes.length }} detached · {{ attachedVolumes.length }} attached
        </span>
      </div>
      <Button variant="outline" size="sm" :disabled="busy" @click="toggleCreate">
        <Plus v-if="!createOpen" aria-hidden="true" />
        {{ createOpen ? 'Cancel' : 'Create volume' }}
      </Button>
    </div>

    <p class="text-xs text-muted-foreground">
      Named volumes survive task replacements and application removal. Deleting a volume is a separate action and is only available once detached from all applications.
    </p>

    <form v-if="createOpen" aria-label="Create named volume" class="space-y-3 rounded-lg border border-border bg-muted/20 p-4" @submit.prevent="submitCreate">
      <div class="grid gap-3 sm:grid-cols-2">
        <div class="space-y-1.5">
          <Label for="new-volume-name" class="text-xs">Volume name</Label>
          <Input id="new-volume-name" v-model="newVolumeName" class="font-mono text-xs" placeholder="postgres-data" required :disabled="busy" />
        </div>
        <div class="space-y-1.5">
          <Label for="new-volume-node" class="text-xs">Storage node</Label>
          <select
            id="new-volume-node"
            v-model="newVolumeNodeId"
            :disabled="busy"
            class="h-9 w-full rounded-md border border-input bg-background px-3 py-1 text-sm text-foreground shadow-xs outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50 disabled:opacity-60"
          >
            <option value="">Select a Swarm node…</option>
            <option v-for="node in nodes" :key="node.id" :value="node.id">
              {{ node.hostname }} ({{ node.role }} · {{ node.readiness }} / {{ node.availability }})
            </option>
          </select>
        </div>
      </div>
      <p v-if="createError" role="alert" class="text-sm text-red-300">{{ createError }}</p>
      <Button type="submit" size="sm" :disabled="busy">
        {{ creating ? 'Creating volume…' : 'Create named volume' }}
      </Button>
    </form>

    <p v-if="error" role="alert" class="text-sm text-red-300">{{ error }}</p>
    <p v-if="actionError" role="alert" class="text-sm text-red-300">{{ actionError }}</p>
    <p v-if="loading && !volumes.length" role="status" class="text-xs text-muted-foreground">Loading volumes…</p>
    <p v-else-if="!volumes.length && !error" class="text-xs text-muted-foreground">
      No application named volumes found in this Swarm cluster.
    </p>

    <div v-if="detachedVolumes.length" class="space-y-2">
      <h4 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Detached volumes (retained data)</h4>
      <ul aria-label="Detached named volumes" class="divide-y divide-border rounded-lg border border-border">
        <li
          v-for="volume in detachedVolumes"
          :key="volume.name"
          class="space-y-2 px-3.5 py-3 text-xs"
        >
          <div class="flex flex-wrap items-start justify-between gap-3">
            <div class="min-w-0 space-y-1">
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-mono text-sm font-medium text-foreground break-all">{{ volume.name }}</span>
                <span class="rounded-full border border-amber-500/30 bg-amber-500/10 px-2 py-0.5 text-amber-200">
                  Detached
                </span>
              </div>
              <p class="text-muted-foreground">
                Storage node: <span class="font-mono text-foreground">{{ nodeLabel(volume) }}</span>
                <span v-if="volume.storageNodeStatus"> · {{ volume.storageNodeStatus }}</span>
                <span v-if="volume.lastApplicationName"> · Last used by <span class="font-medium text-foreground">{{ volume.lastApplicationName }}</span></span>
              </p>
              <p v-if="volume.deleteHint" class="text-muted-foreground">{{ volume.deleteHint }}</p>
            </div>
            <div class="flex shrink-0 items-center gap-2">
              <Button
                v-if="confirmingVolume !== volume.name"
                variant="ghost"
                size="sm"
                class="text-red-300"
                :disabled="busy"
                @click="confirmingVolume = volume.name; actionError = ''"
              >
                <Trash2 aria-hidden="true" />
                {{ volume.canDeleteViaApi ? 'Delete volume' : 'Forget record' }}
              </Button>
            </div>
          </div>
          <div v-if="confirmingVolume === volume.name" class="flex flex-wrap items-center gap-2 border-t border-border pt-2">
            <p class="text-muted-foreground">
              {{ volume.canDeleteViaApi
                ? `Permanently delete volume '${volume.name}' and all of its stored data?`
                : `Remove '${volume.name}' from UnHost's tracking list? Run 'docker volume rm ${volume.name}' on its storage node to erase its files.` }}
            </p>
            <Button
              variant="outline"
              size="sm"
              class="text-red-300"
              :disabled="busy"
              @click="confirmDelete(volume)"
            >
              {{ deletingVolume === volume.name
                ? 'Removing…'
                : (volume.canDeleteViaApi ? 'Confirm delete volume' : 'Confirm forget record') }}
            </Button>
            <Button variant="ghost" size="sm" :disabled="busy" @click="confirmingVolume = null">Cancel</Button>
          </div>
        </li>
      </ul>
    </div>

    <div v-if="attachedVolumes.length" class="space-y-2">
      <h4 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Attached volumes</h4>
      <ul aria-label="Attached named volumes" class="divide-y divide-border rounded-lg border border-border">
        <li
          v-for="volume in attachedVolumes"
          :key="volume.name"
          class="flex flex-wrap items-center justify-between gap-2 px-3.5 py-2.5 text-xs"
        >
          <div class="min-w-0 space-y-0.5">
            <p class="font-mono font-medium text-foreground break-all">{{ volume.name }}</p>
            <p class="text-muted-foreground">
              Mounted by <span class="font-medium text-foreground">{{ volume.attachedApplicationName }}</span>
              <span v-if="volume.mountPath"> at <code class="text-foreground">{{ volume.mountPath }}</code></span>
              · Node: <span class="font-mono text-foreground">{{ nodeLabel(volume) }}</span>
            </p>
          </div>
          <span class="rounded-full border border-emerald-500/30 px-2 py-0.5 text-emerald-300">
            In use
          </span>
        </li>
      </ul>
    </div>
  </section>
</template>
