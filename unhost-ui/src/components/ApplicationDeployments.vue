<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { AlertTriangle, CheckCircle2, ChevronDown, ChevronUp, History, RefreshCw, RotateCcw, ShieldCheck } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import type { Application } from '@/lib/applications'
import {
  listApplicationDeployments,
  redeployApplicationDeployment,
  type ApplicationDeployment,
  type ApplicationDeploymentHistory,
} from '@/lib/deployments'
import type { SwarmTarget } from '@/lib/target'

const props = defineProps<{
  swarmId: SwarmTarget
  application: Application
  disabled?: boolean
}>()

const emit = defineEmits<{ redeployed: [] }>()

const history = ref<ApplicationDeploymentHistory | null>(null)
const loading = ref(false)
const loadError = ref('')
const expandedId = ref<string | null>(null)
const confirmingId = ref<string | null>(null)
const redeployingId = ref<string | null>(null)
const redeployError = ref('')
const redeployNotice = ref('')
const allowKeepCurrentSecretsForId = ref<string | null>(null)

let active = true
let loadController: AbortController | undefined

const deployments = computed(() => history.value?.deployments ?? [])
const latestDeployment = computed(() => history.value?.latestDeployment ?? props.application.latestDeployment ?? null)
const lastWorkingDeployment = computed(() => history.value?.lastWorkingDeployment ?? props.application.lastWorkingDeployment ?? null)

const busy = computed(() => Boolean(props.disabled) || redeployingId.value !== null)

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function shortDigest(digest: string | null) {
  if (!digest) return '—'
  if (digest.startsWith('sha256:') && digest.length > 19) {
    return `${digest.slice(0, 19)}…`
  }
  return digest
}

function shortCommit(commit: string | null) {
  return commit ? commit.slice(0, 7) : null
}

function formatTimestamp(ms: number | null) {
  return ms ? new Date(ms).toLocaleString() : '—'
}

function triggerLabel(item: ApplicationDeployment) {
  switch (item.trigger) {
    case 'deploy': return 'Initial deploy'
    case 'git_deploy': return 'Git deploy'
    case 'github_push': return 'GitHub push'
    case 'image_update': return 'Image update'
    case 'env_update': return 'Environment update'
    case 'secret_create': return 'Secret added'
    case 'secret_rotate': return 'Secret rotated'
    case 'secret_remove': return 'Secret removed'
    case 'redeploy': return item.sourceConfigVersion ? `Redeploy of v${item.sourceConfigVersion}` : 'Redeploy'
    case 'rollback': return 'Rollback'
    case 'baseline': return 'Baseline'
    default: return item.trigger
  }
}

function statusClass(status: ApplicationDeployment['status']) {
  if (status === 'succeeded') return 'border-emerald-500/30 text-emerald-300'
  if (status === 'failed') return 'border-red-500/30 text-red-300'
  if (status === 'deploying') return 'border-amber-500/30 text-amber-300'
  return 'border-border text-muted-foreground'
}

function recoveryClass(status: ApplicationDeployment['recoveryStatus']) {
  if (status === 'succeeded') return 'border-emerald-500/30 text-emerald-300'
  if (status === 'failed') return 'border-red-500/30 text-red-300'
  if (status === 'recovering') return 'border-amber-500/30 text-amber-300'
  return 'border-border text-muted-foreground'
}

function recoveryLabel(item: ApplicationDeployment) {
  switch (item.recoveryStatus) {
    case 'recovering':
      return item.recoveryTargetConfigVersion ? `Restoring v${item.recoveryTargetConfigVersion}…` : 'Restoring…'
    case 'succeeded':
      return item.recoveryTargetConfigVersion ? `Restored v${item.recoveryTargetConfigVersion}` : 'Recovered'
    case 'failed':
      return item.recoveryTargetConfigVersion ? `Recovery to v${item.recoveryTargetConfigVersion} failed` : 'Recovery failed'
    case 'skipped':
      return 'No prior working version'
    case 'superseded':
      return 'Recovery superseded'
    default:
      return ''
  }
}

async function loadHistory(silent = false) {
  loadController?.abort()
  const controller = new AbortController()
  loadController = controller
  if (!silent) loading.value = true
  loadError.value = ''
  try {
    const result = await listApplicationDeployments(props.swarmId, props.application.id, controller.signal)
    if (!controller.signal.aborted && active) {
      history.value = result
    }
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      loadError.value = errorMessage(cause)
    }
  } finally {
    if (loadController === controller) loading.value = false
  }
}

function toggleExpanded(id: string) {
  expandedId.value = expandedId.value === id ? null : id
}

function openConfirmRedeploy(id: string) {
  confirmingId.value = id
  redeployError.value = ''
  redeployNotice.value = ''
  allowKeepCurrentSecretsForId.value = null
}

function cancelConfirmRedeploy() {
  confirmingId.value = null
  redeployError.value = ''
  allowKeepCurrentSecretsForId.value = null
}

async function confirmRedeploy(item: ApplicationDeployment, keepCurrentSecrets = false) {
  if (busy.value) return
  const version = props.application.version
  if (version === null || version === undefined) {
    redeployError.value = 'Refresh the application before redeploying a previous version.'
    return
  }
  redeployingId.value = item.id
  redeployError.value = ''
  redeployNotice.value = ''
  try {
    const result = await redeployApplicationDeployment(
      props.swarmId,
      props.application.id,
      item.id,
      version,
      { keepCurrentSecrets },
    )
    if (!active) return
    confirmingId.value = null
    allowKeepCurrentSecretsForId.value = null
    const extraNotes = result.warnings?.length ? ` ${result.warnings.join(' ')}` : ''
    redeployNotice.value = `Started deployment v${result.deployment.configVersion} from working version v${item.configVersion}.${extraNotes}`
    await loadHistory(true)
    emit('redeployed')
  } catch (cause) {
    if (!active) return
    const text = errorMessage(cause)
    redeployError.value = text
    if (!keepCurrentSecrets && text.includes('redeploy with current secrets')) {
      allowKeepCurrentSecretsForId.value = item.id
    }
  } finally {
    redeployingId.value = null
  }
}

watch(
  () => [
    props.application.id,
    props.application.version,
    props.application.latestDeployment?.id,
    props.application.latestDeployment?.status,
    props.application.latestDeployment?.recoveryStatus,
    props.application.lastWorkingDeployment?.id,
  ],
  () => {
    void loadHistory(true)
  },
)

onMounted(() => {
  void loadHistory(false)
})

onBeforeUnmount(() => {
  active = false
  loadController?.abort()
})
</script>

<template>
  <section aria-labelledby="deployments-heading" class="space-y-4 border-t border-border pt-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex flex-wrap items-center gap-2">
        <History class="size-4 text-muted-foreground" aria-hidden="true" />
        <h4 id="deployments-heading" class="text-sm font-medium">Deployments &amp; recovery</h4>
        <span
          v-if="lastWorkingDeployment"
          class="inline-flex items-center gap-1 rounded-full border border-emerald-500/30 px-2 py-0.5 text-[11px] text-emerald-300"
        >
          <ShieldCheck class="size-3" aria-hidden="true" />
          Last working: v{{ lastWorkingDeployment.configVersion }}
        </span>
        <span
          v-else
          class="rounded-full border border-border px-2 py-0.5 text-[11px] text-muted-foreground"
        >
          No verified working version yet
        </span>
      </div>
      <Button type="button" variant="outline" size="sm" :disabled="loading || busy" @click="loadHistory(false)">
        <RefreshCw class="size-3.5" aria-hidden="true" /> Refresh history
      </Button>
    </div>

    <div
      v-if="latestDeployment && latestDeployment.status === 'failed'"
      role="alert"
      class="space-y-1.5 rounded-lg border p-3 text-xs"
      :class="latestDeployment.recoveryStatus === 'succeeded'
        ? 'border-amber-500/40 bg-amber-500/10'
        : 'border-red-500/40 bg-red-500/10'"
    >
      <div class="flex flex-wrap items-center gap-2 font-medium">
        <CheckCircle2 v-if="latestDeployment.recoveryStatus === 'succeeded'" class="size-4 text-emerald-300" aria-hidden="true" />
        <AlertTriangle v-else class="size-4 text-red-300" aria-hidden="true" />
        <span>
          Latest attempt v{{ latestDeployment.configVersion }} failed
          <template v-if="latestDeployment.recoveryStatus === 'succeeded' && latestDeployment.recoveryTargetConfigVersion">
            — automatically restored working version v{{ latestDeployment.recoveryTargetConfigVersion }}
          </template>
          <template v-else-if="latestDeployment.recoveryStatus === 'recovering' && latestDeployment.recoveryTargetConfigVersion">
            — restoring working version v{{ latestDeployment.recoveryTargetConfigVersion }}…
          </template>
          <template v-else-if="latestDeployment.recoveryStatus === 'failed'">
            — automatic recovery failed
          </template>
          <template v-else-if="latestDeployment.recoveryStatus === 'skipped'">
            — no previous working version to restore
          </template>
        </span>
      </div>
      <p v-if="latestDeployment.failureReason" class="text-muted-foreground">
        Failure: {{ latestDeployment.failureReason }}
      </p>
      <p v-if="latestDeployment.recoveryMessage" class="text-foreground">
        Recovery: {{ latestDeployment.recoveryMessage }}
      </p>
    </div>

    <p v-if="redeployNotice" role="status" class="text-xs text-emerald-300">{{ redeployNotice }}</p>
    <p v-if="redeployError" role="alert" class="text-xs text-red-300">{{ redeployError }}</p>
    <p v-if="loadError" role="alert" class="text-xs text-red-300">{{ loadError }}</p>

    <p v-if="loading && !deployments.length" role="status" class="text-xs text-muted-foreground">
      Loading deployment history…
    </p>
    <p v-else-if="!deployments.length && !loadError" class="text-xs text-muted-foreground">
      No deployment attempts have been recorded yet. Updates to the image, environment variables, or secrets will appear here.
    </p>

    <ul v-else aria-label="Deployment history" class="divide-y divide-border overflow-hidden rounded-lg border border-border bg-background/40 text-xs">
      <li v-for="item in deployments" :key="item.id" class="space-y-2 p-3">
        <div class="flex flex-wrap items-start justify-between gap-2">
          <div class="min-w-0 space-y-1">
            <div class="flex flex-wrap items-center gap-1.5">
              <span class="font-mono font-semibold text-foreground">v{{ item.configVersion }}</span>
              <span class="rounded-full border px-2 py-0.5 text-[11px] capitalize" :class="statusClass(item.status)">
                {{ item.status }}
              </span>
              <span class="rounded-full border border-border px-2 py-0.5 text-[11px] text-muted-foreground">
                {{ triggerLabel(item) }}
              </span>
              <span
                v-if="item.isLastWorking"
                class="rounded-full border border-emerald-500/40 bg-emerald-500/10 px-2 py-0.5 text-[11px] font-medium text-emerald-300"
              >
                Last working
              </span>
              <span
                v-if="item.recoveryStatus !== 'none'"
                class="rounded-full border px-2 py-0.5 text-[11px]"
                :class="recoveryClass(item.recoveryStatus)"
              >
                {{ recoveryLabel(item) }}
              </span>
            </div>

            <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-muted-foreground">
              <span v-if="item.imageDigest" class="font-mono" :title="item.imageDigest">
                Digest: <code class="text-foreground">{{ shortDigest(item.imageDigest) }}</code>
              </span>
              <span v-else-if="item.image" class="font-mono" :title="item.image">
                Image: <code class="text-foreground">{{ item.image }}</code>
              </span>
              <span v-if="item.gitCommit" class="font-mono" :title="item.gitCommit">
                Git: <code class="text-foreground">{{ shortCommit(item.gitCommit) }}</code>
                <template v-if="item.gitRef"> ({{ item.gitRef }})</template>
              </span>
              <span>
                {{ item.environmentVariables.length }} env · {{ item.secrets.length }} {{ item.secrets.length === 1 ? 'secret' : 'secrets' }}
              </span>
              <span>{{ formatTimestamp(item.createdAt) }}</span>
            </div>

            <p v-if="item.failureReason" class="break-words text-red-300">
              Failure: {{ item.failureReason }}
            </p>
            <p v-if="item.recoveryMessage" class="break-words text-muted-foreground">
              Recovery: {{ item.recoveryMessage }}
            </p>
            <p v-if="item.notes" class="break-words text-muted-foreground">
              {{ item.notes }}
            </p>
          </div>

          <div class="flex shrink-0 flex-wrap items-center gap-1.5">
            <Button
              type="button"
              variant="ghost"
              size="sm"
              :aria-expanded="expandedId === item.id"
              @click="toggleExpanded(item.id)"
            >
              <ChevronUp v-if="expandedId === item.id" class="size-3.5" aria-hidden="true" />
              <ChevronDown v-else class="size-3.5" aria-hidden="true" />
              Details
            </Button>
            <Button
              v-if="item.status === 'succeeded' && confirmingId !== item.id"
              type="button"
              variant="outline"
              size="sm"
              :disabled="busy"
              @click="openConfirmRedeploy(item.id)"
            >
              <RotateCcw class="size-3.5" aria-hidden="true" /> Redeploy v{{ item.configVersion }}
            </Button>
          </div>
        </div>

        <div
          v-if="confirmingId === item.id"
          class="flex flex-wrap items-center gap-2 rounded-md border border-border bg-muted/30 p-2.5"
        >
          <span class="text-muted-foreground">
            Redeploy version v{{ item.configVersion }}? This restores its image and runtime settings while leaving volume contents intact.
          </span>
          <Button
            type="button"
            size="sm"
            :disabled="busy"
            @click="confirmRedeploy(item, false)"
          >
            {{ redeployingId === item.id ? 'Redeploying…' : `Confirm redeploy v${item.configVersion}` }}
          </Button>
          <Button
            v-if="allowKeepCurrentSecretsForId === item.id"
            type="button"
            variant="outline"
            size="sm"
            :disabled="busy"
            @click="confirmRedeploy(item, true)"
          >
            Redeploy keeping current secrets
          </Button>
          <Button type="button" variant="ghost" size="sm" :disabled="busy" @click="cancelConfirmRedeploy">
            Cancel
          </Button>
        </div>

        <div v-if="expandedId === item.id" class="space-y-2 rounded-md border border-border/70 bg-muted/20 p-3">
          <dl class="grid gap-2 sm:grid-cols-2">
            <div class="min-w-0 sm:col-span-2">
              <dt class="text-muted-foreground">Pinned image</dt>
              <dd class="break-all font-mono">{{ item.image ?? 'Unavailable' }}</dd>
            </div>
            <div v-if="item.gitCommit" class="min-w-0 sm:col-span-2">
              <dt class="text-muted-foreground">Git commit</dt>
              <dd class="break-all font-mono">{{ item.gitCommit }}<template v-if="item.gitRef"> · {{ item.gitRef }}</template></dd>
            </div>
            <div>
              <dt class="text-muted-foreground">Started</dt>
              <dd>{{ formatTimestamp(item.createdAt) }}</dd>
            </div>
            <div>
              <dt class="text-muted-foreground">Finished</dt>
              <dd>{{ formatTimestamp(item.finishedAt) }}</dd>
            </div>
            <div v-if="item.recoveredAt">
              <dt class="text-muted-foreground">Recovered</dt>
              <dd>{{ formatTimestamp(item.recoveredAt) }}</dd>
            </div>
          </dl>

          <div v-if="item.environmentVariables.length" class="space-y-1 border-t border-border/70 pt-2">
            <p class="font-medium text-muted-foreground">Environment variables</p>
            <ul class="space-y-0.5 font-mono">
              <li v-for="env in item.environmentVariables" :key="env.name" class="break-all">
                {{ env.name }}={{ env.value }}
              </li>
            </ul>
          </div>

          <div v-if="item.secrets.length" class="space-y-1 border-t border-border/70 pt-2">
            <p class="font-medium text-muted-foreground">Secret references (values are never stored)</p>
            <ul class="space-y-0.5 font-mono">
              <li v-for="sec in item.secrets" :key="`${sec.name}-${sec.version}`" class="break-all">
                {{ sec.name }} (v{{ sec.version }}) → {{ sec.mountPath }}
              </li>
            </ul>
          </div>
        </div>
      </li>
    </ul>
  </section>
</template>
