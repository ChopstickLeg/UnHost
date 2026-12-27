<script setup lang="ts">
import { computed } from 'vue'
import type { ServiceMode, ServiceTask } from '@/lib/applications'

const props = defineProps<{
  tasks: ServiceTask[]
  serviceMode?: ServiceMode | null
}>()

const runningCount = computed(() => props.tasks.filter(task => task.state === 'running').length)
const showSlot = computed(() => props.serviceMode !== 'global' && props.serviceMode !== 'global-job')

function stateClass(state: string | null) {
  if (state === 'running' || state === 'complete') return 'text-emerald-400'
  if (state === 'failed' || state === 'rejected' || state === 'orphaned') return 'text-red-300'
  if (state === 'shutdown' || state === 'remove') return 'text-muted-foreground'
  if (state) return 'text-amber-300'
  return 'text-muted-foreground'
}

function shortId(id: string) {
  return id.length > 12 ? id.slice(0, 12) : id
}

function formatTimestamp(value: string | null) {
  if (!value) return '—'
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return date.toLocaleString()
}
</script>

<template>
  <section aria-labelledby="service-tasks-heading" class="space-y-2.5 border-t border-border pt-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <h4 id="service-tasks-heading" class="text-sm font-medium">Tasks</h4>
      <span class="text-xs text-muted-foreground tabular-nums">
        {{ runningCount }} running · {{ tasks.length }} {{ tasks.length === 1 ? 'task' : 'tasks' }}
      </span>
    </div>

    <p v-if="!tasks.length" class="text-xs text-muted-foreground">
      No tasks reported by Docker Swarm.
    </p>

    <div v-else class="overflow-x-auto rounded-lg border border-border bg-background/40">
      <table class="w-full text-left text-xs">
        <thead class="border-b border-border text-muted-foreground">
          <tr>
            <th scope="col" class="px-3 py-2 font-medium">Task</th>
            <th v-if="showSlot" scope="col" class="px-3 py-2 font-medium">Slot</th>
            <th scope="col" class="px-3 py-2 font-medium">Node</th>
            <th scope="col" class="px-3 py-2 font-medium">State</th>
            <th scope="col" class="px-3 py-2 font-medium">Details</th>
            <th scope="col" class="px-3 py-2 font-medium">Updated</th>
          </tr>
        </thead>
        <tbody class="divide-y divide-border">
          <tr v-for="task in tasks" :key="task.taskId">
            <th scope="row" class="px-3 py-2 font-mono font-normal whitespace-nowrap" :title="task.taskId">
              {{ shortId(task.taskId) }}
            </th>
            <td v-if="showSlot" class="px-3 py-2 tabular-nums text-muted-foreground">
              {{ task.slot ?? '—' }}
            </td>
            <td class="px-3 py-2 whitespace-nowrap" :title="task.nodeId ?? undefined">
              {{ task.nodeHostname ?? (task.nodeId ? shortId(task.nodeId) : 'Unassigned') }}
            </td>
            <td class="px-3 py-2 whitespace-nowrap">
              <span class="capitalize" :class="stateClass(task.state)">{{ task.state ?? 'unknown' }}</span>
              <span
                v-if="task.desiredState && task.desiredState !== task.state"
                class="ml-1 text-muted-foreground"
              >
                (desired: {{ task.desiredState }})
              </span>
            </td>
            <td class="max-w-xs px-3 py-2 break-words">
              <p v-if="task.error" class="text-red-300">{{ task.error }}</p>
              <p v-if="task.message" class="text-muted-foreground">{{ task.message }}</p>
              <span v-if="!task.error && !task.message" class="text-muted-foreground">—</span>
            </td>
            <td class="px-3 py-2 whitespace-nowrap text-muted-foreground tabular-nums">
              {{ formatTimestamp(task.updatedAt ?? task.createdAt) }}
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </section>
</template>
