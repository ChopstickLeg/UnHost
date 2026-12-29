<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import { ShieldCheck } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import {
  getAgentPkiStatus,
  promoteNextCa,
  renewServerCertificate,
  retirePreviousCa,
  stageNextCa,
  type AgentPkiStatus,
} from '@/lib/agents'

const status = ref<AgentPkiStatus | null>(null)
const loading = ref(false)
const busy = ref(false)
const error = ref('')
const notice = ref('')

const phaseLabel = computed(() => {
  switch (status.value?.rotationPhase) {
    case 'staged':
      return 'Staged (dual-CA bundle)'
    case 'transitioning':
      return 'Transitioning (renewing agents)'
    default:
      return 'Steady'
  }
})

function shortFp(value: string | null | undefined) {
  if (!value) return '—'
  return `${value.slice(0, 12)}…${value.slice(-8)}`
}

function formatDate(iso: string | null | undefined) {
  if (!iso) return '—'
  const date = new Date(iso)
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleDateString(undefined, {
    year: 'numeric',
    month: 'short',
    day: 'numeric',
  })
}

async function refresh() {
  if (loading.value || busy.value) return
  loading.value = true
  try {
    status.value = await getAgentPkiStatus()
    error.value = ''
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : 'Unable to load agent certificate status.'
  } finally {
    loading.value = false
  }
}

async function runAction(
  action: 'renew-server' | 'stage-ca' | 'promote-ca' | 'force-promote-ca' | 'retire-ca' | 'force-retire-ca',
) {
  if (busy.value) return
  if (action === 'force-promote-ca' && !window.confirm(
    'Some agents have not confirmed the dual-CA bundle yet. Force-promoting switches the signing CA now; agents without the new CA must re-enroll.',
  )) return
  if (action === 'force-retire-ca' && !window.confirm(
    'Some agents have not renewed onto the active CA yet. Force-retiring drops trust in the previous CA immediately.',
  )) return

  busy.value = true
  error.value = ''
  notice.value = ''
  try {
    if (action === 'renew-server') {
      status.value = await renewServerCertificate()
      notice.value = 'Rotated control-plane gRPC server TLS certificate without restarting.'
    } else if (action === 'stage-ca') {
      status.value = await stageNextCa()
      notice.value = 'Staged next root CA and pushed dual-CA trust bundle to connected agents.'
    } else if (action === 'promote-ca' || action === 'force-promote-ca') {
      status.value = await promoteNextCa(action === 'force-promote-ca')
      notice.value = 'Promoted new active root CA, rotated server certificate, and triggered connected agent renewals.'
    } else {
      status.value = await retirePreviousCa(action === 'force-retire-ca')
      notice.value = 'Retired previous root CA and pruned agent trust bundles to the active CA.'
    }
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : 'Certificate rotation action failed.'
  } finally {
    busy.value = false
  }
}

defineExpose({ refresh })
onMounted(refresh)
useIntervalFn(() => {
  if (status.value && status.value.rotationPhase !== 'steady') {
    void refresh()
  }
}, 4000)
</script>

<template>
  <section class="rounded-xl border bg-card p-5 space-y-4" aria-labelledby="agent-pki-heading">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div class="flex items-center gap-2">
        <ShieldCheck class="size-4 text-muted-foreground" aria-hidden="true" />
        <h3 id="agent-pki-heading" class="text-base font-semibold">Agent TLS &amp; root CA</h3>
        <span
          v-if="status"
          class="rounded-full border px-2.5 py-0.5 text-xs font-medium"
          :class="status.rotationPhase === 'steady' ? 'text-emerald-300 border-emerald-500/40' : 'text-amber-300 border-amber-500/40'"
        >
          {{ phaseLabel }}
        </span>
      </div>
      <div class="flex flex-wrap gap-2">
        <Button variant="outline" size="sm" :disabled="loading || busy" @click="refresh">Refresh PKI</Button>
        <Button variant="outline" size="sm" :disabled="busy || !status" @click="runAction('renew-server')">
          Renew server cert
        </Button>
        <Button
          v-if="status?.rotationPhase === 'steady'"
          size="sm"
          :disabled="busy"
          @click="runAction('stage-ca')"
        >
          Rotate root CA
        </Button>
        <template v-else-if="status?.rotationPhase === 'staged'">
          <Button
            size="sm"
            :disabled="busy || !status.readyToPromote"
            @click="runAction('promote-ca')"
          >
            Promote new CA
          </Button>
          <Button
            v-if="!status.readyToPromote"
            variant="ghost"
            size="sm"
            class="text-amber-300"
            :disabled="busy"
            @click="runAction('force-promote-ca')"
          >
            Force promote
          </Button>
        </template>
        <template v-else-if="status?.rotationPhase === 'transitioning'">
          <Button
            size="sm"
            :disabled="busy || !status.readyToRetire"
            @click="runAction('retire-ca')"
          >
            Retire previous CA
          </Button>
          <Button
            v-if="!status.readyToRetire"
            variant="ghost"
            size="sm"
            class="text-amber-300"
            :disabled="busy"
            @click="runAction('force-retire-ca')"
          >
            Force retire
          </Button>
        </template>
      </div>
    </div>

    <p v-if="error" role="alert" class="text-sm text-red-300">{{ error }}</p>
    <p v-if="notice" role="status" class="text-sm text-emerald-300">{{ notice }}</p>

    <div v-if="status" class="grid gap-3 text-sm sm:grid-cols-2">
      <div class="rounded-lg border bg-background/40 p-3 space-y-1">
        <div class="text-xs uppercase tracking-wide text-muted-foreground">gRPC server certificate</div>
        <div class="font-mono text-xs break-all" data-testid="server-cert-serial">
          Serial {{ status.serverCertificateSerial }}
        </div>
        <div class="text-muted-foreground">
          Expires {{ formatDate(status.serverCertificateExpiresAt) }} · Auto-renews within 30 days
        </div>
      </div>

      <div class="rounded-lg border bg-background/40 p-3 space-y-1">
        <div class="text-xs uppercase tracking-wide text-muted-foreground">Active root CA</div>
        <div class="font-mono text-xs" :title="status.activeCaFingerprintSha256" data-testid="active-ca-fp">
          {{ shortFp(status.activeCaFingerprintSha256) }}
        </div>
        <div class="text-muted-foreground">
          Expires {{ formatDate(status.activeCaExpiresAt) }}
          <template v-if="status.nextCaFingerprintSha256">
            · Next CA {{ shortFp(status.nextCaFingerprintSha256) }}
          </template>
          <template v-else-if="status.previousCaFingerprintSha256">
            · Previous CA {{ shortFp(status.previousCaFingerprintSha256) }}
          </template>
        </div>
      </div>
    </div>

    <div v-if="status && status.agents.length && status.rotationPhase !== 'steady'" class="space-y-2">
      <div class="text-xs font-medium uppercase tracking-wide text-muted-foreground">
        Agent rotation convergence
      </div>
      <div class="divide-y rounded-lg border text-sm">
        <div
          v-for="agent in status.agents"
          :key="agent.clusterId"
          class="flex flex-wrap items-center justify-between gap-2 px-3 py-2"
        >
          <span>{{ agent.label || agent.hostname || agent.clusterId }}</span>
          <span class="text-xs text-muted-foreground">
            <template v-if="status.rotationPhase === 'staged'">
              <template v-if="agent.hasStagedCa">Dual-CA bundle synced</template>
              <template v-else-if="agent.connected && !agent.supportsTrustBundleSync">Upgrade agent before rotating</template>
              <template v-else>Waiting for agent sync</template>
            </template>
            <template v-else>
              {{ agent.usingActiveCa ? 'Renewed onto new CA' : 'Still using previous CA' }}
            </template>
          </span>
        </div>
      </div>
    </div>
  </section>
</template>
