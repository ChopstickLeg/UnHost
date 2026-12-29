<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import { Plus } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { listAgents, ping, removeRevoked, revoke, type Agent } from '@/lib/agents'
import AgentEnrollment from './AgentEnrollment.vue'
import AgentPkiPanel from './AgentPkiPanel.vue'
import ClusterPanel from './LocalClusterPanel.vue'

const agents = ref<Agent[]>([])
const adding = ref(false)
const waiting = ref('')
const selected = ref('')
const pending = ref(false)
const refreshing = ref(false)
const error = ref('')
const listError = ref('')
const latency = ref<number>()
const active = computed(() => agents.value.find(agent => agent.clusterId === selected.value))

function name(agent: Agent) {
  return agent.label || agent.hostname || agent.clusterId
}

function select(id: string) {
  selected.value = id
  latency.value = undefined
  error.value = ''
}

function closeEnrollment() {
  adding.value = false
  waiting.value = ''
}

async function refresh() {
  if (refreshing.value || pending.value) return
  refreshing.value = true
  try {
    agents.value = await listAgents()
    listError.value = ''
    if (agents.value.some(agent => agent.clusterId === waiting.value)) {
      select(waiting.value)
      closeEnrollment()
    }
    if (!active.value?.connected || active.value.revoked) latency.value = undefined
  } catch (cause) {
    listError.value = cause instanceof Error ? cause.message : 'Unable to load remote swarms.'
  } finally {
    refreshing.value = false
  }
}

async function run(agent: Agent, action: 'ping' | 'revoke' | 'remove') {
  if (pending.value || refreshing.value) return
  if (action === 'revoke' && !window.confirm(
    `Revoke access for ${name(agent)}? The agent will disconnect and must enroll again. Docker services will keep running.`,
  )) return
  pending.value = true
  latency.value = undefined
  error.value = ''
  try {
    if (action === 'ping') latency.value = await ping(agent.clusterId)
    else if (action === 'revoke') {
      await revoke(agent.clusterId)
      agent.revoked = true
      agent.connected = false
    } else {
      await removeRevoked(agent.clusterId)
      agents.value = agents.value.filter(item => item.clusterId !== agent.clusterId)
      if (selected.value === agent.clusterId) selected.value = ''
    }
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : 'Unable to contact the agent.'
  } finally {
    pending.value = false
  }
}

onMounted(refresh)
useIntervalFn(refresh, computed(() => waiting.value ? 4000 : 30000))
</script>

<template>
  <section class="space-y-5" aria-labelledby="remote-heading">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <h2 id="remote-heading" class="text-3xl font-semibold tracking-tight">Remote swarms</h2>
      <div class="flex gap-2">
        <Button variant="outline" :disabled="pending || refreshing" @click="refresh">Refresh agents</Button>
        <Button v-if="!adding" @click="adding = true"><Plus aria-hidden="true" />Add remote swarm</Button>
      </div>
    </div>
    <AgentEnrollment v-if="adding" @close="closeEnrollment" @waiting="waiting = $event" />
    <AgentPkiPanel />
    <p v-if="listError" role="alert" class="text-sm text-red-300">{{ listError }}</p>
    <p v-else-if="!agents.length && !adding" class="text-sm text-muted-foreground">
      {{ refreshing ? 'Checking agents…' : 'Add a remote swarm to connect an existing manager or initialize a new swarm on a standalone Docker host.' }}
    </p>
    <div v-if="agents.length" class="divide-y overflow-hidden rounded-xl border bg-card">
      <button v-for="agent in agents" :key="agent.clusterId" type="button"
        class="flex w-full flex-wrap items-center justify-between gap-3 px-5 py-4 text-left text-sm hover:bg-muted focus-visible:outline-offset-[-3px]"
        :class="{ 'bg-muted': active === agent }" :aria-pressed="active === agent"
        :disabled="pending" @click="select(agent.clusterId)">
        <span class="min-w-0 break-all">
          <span class="block font-medium">{{ name(agent) }}</span>
          <span class="text-muted-foreground">{{ agent.label && agent.hostname ? agent.hostname + ' · ' : '' }}{{ agent.clusterId }}</span>
        </span>
        <span class="flex items-center gap-2">
          <span class="size-2 rounded-full" :class="agent.revoked ? 'bg-red-400' : agent.connected ? 'bg-emerald-400' : 'bg-muted-foreground'" />
          {{ agent.revoked ? 'Revoked' : agent.connected ? 'Connected' : 'Offline' }}
        </span>
      </button>
    </div>
    <template v-if="active">
      <div class="flex flex-wrap items-center gap-3 text-sm">
        <span v-if="active.agentVersion" class="text-muted-foreground">Agent {{ active.agentVersion }}</span>
        <template v-if="active.revoked">
          <span>Enroll a new agent to reconnect this host.</span>
          <Button variant="ghost" class="ml-auto text-red-300" :disabled="pending || refreshing" @click="run(active, 'remove')">Remove</Button>
        </template>
        <template v-else>
          <Button v-if="active.connected" variant="outline" :disabled="pending || refreshing" @click="run(active, 'ping')">Ping agent</Button>
          <span v-else>Check the agent on the remote host, then refresh agents.</span>
          <span v-if="latency !== undefined" role="status">{{ latency }} ms round trip</span>
          <Button variant="ghost" class="ml-auto text-red-300" :disabled="pending || refreshing" @click="run(active, 'revoke')">Revoke access</Button>
        </template>
      </div>
      <p v-if="error" role="alert" class="text-sm text-red-300">{{ error }}</p>
      <ClusterPanel v-if="active.connected && !active.revoked" :key="active.clusterId"
        :remote-id="active.clusterId" :remote-name="name(active)" />
    </template>
  </section>
</template>
