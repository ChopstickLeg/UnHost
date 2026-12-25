<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { Check, CheckCircle2, Copy, Loader2, XCircle } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { copyText } from '@/lib/clipboard'
import type { GitBuild } from '@/lib/gitBuilds'

const props = defineProps<{
  build: GitBuild
  existingApplication?: boolean
  canceling?: boolean
}>()

const emit = defineEmits<{
  cancel: [buildId: string]
}>()

const logContainer = ref<HTMLElement | null>(null)
const copiedField = ref<'commit' | 'digest' | null>(null)

const stages = ['clone', 'build', 'push', 'deploy'] as const
const stageLabels: Record<string, string> = {
  clone: 'Clone',
  build: 'Build',
  push: 'Push',
  deploy: 'Deploy',
}

const isActive = computed(() => props.build.status === 'queued' || props.build.status === 'running')
const canCancel = computed(() => isActive.value && props.build.currentStage !== 'deploy')

function stageState(stage: (typeof stages)[number]): 'pending' | 'active' | 'done' | 'failed' {
  const stageIdx = stages.indexOf(stage)
  if (props.build.status === 'succeeded') return 'done'

  if (props.build.status === 'failed' || props.build.status === 'canceled') {
    const failedIdx = props.build.failedStage ? stages.indexOf(props.build.failedStage as (typeof stages)[number]) : -1
    if (failedIdx === stageIdx) return 'failed'
    if (failedIdx > stageIdx) return 'done'
    return 'pending'
  }

  const currentIdx = stages.indexOf(props.build.currentStage as (typeof stages)[number])
  if (currentIdx === stageIdx) return 'active'
  if (currentIdx > stageIdx) return 'done'
  return 'pending'
}

const statusTone = computed(() => {
  if (props.build.status === 'succeeded') return 'text-emerald-400'
  if (props.build.status === 'failed' || props.build.status === 'canceled') return 'text-red-300'
  return 'text-amber-300'
})

const preservedRunningNote = computed(() =>
  props.existingApplication &&
  (props.build.status === 'failed' || props.build.status === 'canceled') &&
  props.build.failedStage !== null &&
  props.build.failedStage !== 'deploy',
)

watch(
  () => props.build.logs,
  async () => {
    await nextTick()
    if (logContainer.value) {
      logContainer.value.scrollTop = logContainer.value.scrollHeight
    }
  },
)

async function copyValue(field: 'commit' | 'digest', value: string) {
  try {
    await copyText(value)
    copiedField.value = field
    setTimeout(() => {
      if (copiedField.value === field) copiedField.value = null
    }, 2000)
  } catch {
    // Ignore clipboard rejection.
  }
}
</script>

<template>
  <div class="space-y-3 rounded-lg border border-border bg-muted/20 p-4" data-testid="git-build-progress">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex flex-wrap items-center gap-2 text-sm">
        <Loader2 v-if="isActive" class="size-4 animate-spin text-amber-300" aria-hidden="true" />
        <CheckCircle2 v-else-if="build.status === 'succeeded'" class="size-4 text-emerald-400" aria-hidden="true" />
        <XCircle v-else class="size-4 text-red-300" aria-hidden="true" />
        <span class="font-medium capitalize" :class="statusTone">{{ build.status }}</span>
        <span v-if="build.failedStage" class="rounded bg-red-500/15 px-2 py-0.5 text-xs font-medium text-red-300">
          Failed at {{ build.failedStage }}
        </span>
        <span v-else-if="isActive" class="text-xs text-muted-foreground">
          Stage: {{ stageLabels[build.currentStage] ?? build.currentStage }}
        </span>
      </div>
      <Button
        v-if="canCancel"
        type="button"
        variant="ghost"
        size="sm"
        class="text-red-300"
        :disabled="canceling"
        @click="emit('cancel', build.id)"
      >
        {{ canceling ? 'Canceling…' : 'Cancel build' }}
      </Button>
    </div>

    <ol aria-label="Build stages" class="grid grid-cols-2 gap-2 sm:grid-cols-4">
      <li
        v-for="stage in stages"
        :key="stage"
        class="flex items-center gap-2 rounded-md border px-2.5 py-1.5 text-xs"
        :class="{
          'border-emerald-500/40 bg-emerald-500/10 text-emerald-300': stageState(stage) === 'done',
          'border-amber-500/40 bg-amber-500/10 text-amber-200': stageState(stage) === 'active',
          'border-red-500/40 bg-red-500/10 text-red-300': stageState(stage) === 'failed',
          'border-border bg-background/40 text-muted-foreground': stageState(stage) === 'pending',
        }"
      >
        <CheckCircle2 v-if="stageState(stage) === 'done'" class="size-3.5 shrink-0" aria-hidden="true" />
        <Loader2 v-else-if="stageState(stage) === 'active'" class="size-3.5 shrink-0 animate-spin" aria-hidden="true" />
        <XCircle v-else-if="stageState(stage) === 'failed'" class="size-3.5 shrink-0" aria-hidden="true" />
        <span v-else class="size-2 shrink-0 rounded-full bg-muted-foreground/40" aria-hidden="true" />
        <span>{{ stageLabels[stage] }}</span>
      </li>
    </ol>

    <dl class="grid gap-2 text-xs sm:grid-cols-2">
      <div class="min-w-0">
        <dt class="text-muted-foreground">Requested revision</dt>
        <dd class="truncate font-mono">{{ build.requestedRef }}</dd>
      </div>
      <div class="min-w-0">
        <dt class="text-muted-foreground">Resolved commit</dt>
        <dd v-if="build.resolvedCommit" class="flex items-center gap-1.5">
          <code class="truncate" :title="build.resolvedCommit">{{ build.resolvedCommit.slice(0, 12) }}</code>
          <Button type="button" variant="ghost" size="icon-sm" aria-label="Copy commit SHA" @click="copyValue('commit', build.resolvedCommit)">
            <Check v-if="copiedField === 'commit'" class="size-3" aria-hidden="true" />
            <Copy v-else class="size-3" aria-hidden="true" />
          </Button>
        </dd>
        <dd v-else class="text-muted-foreground">—</dd>
      </div>
      <div v-if="build.imageDigest" class="min-w-0 sm:col-span-2">
        <dt class="text-muted-foreground">Pushed image digest</dt>
        <dd class="flex items-center gap-1.5">
          <code class="truncate" :title="build.imageReference ?? build.imageDigest">{{ build.imageReference ?? build.imageDigest }}</code>
          <Button type="button" variant="ghost" size="icon-sm" aria-label="Copy pushed digest" @click="copyValue('digest', build.imageDigest)">
            <Check v-if="copiedField === 'digest'" class="size-3" aria-hidden="true" />
            <Copy v-else class="size-3" aria-hidden="true" />
          </Button>
        </dd>
      </div>
    </dl>

    <div v-if="build.errorMessage" role="alert" class="space-y-1 rounded-md border border-red-500/30 bg-red-500/10 p-3 text-xs text-red-200">
      <p class="font-medium">{{ build.errorMessage }}</p>
      <p v-if="preservedRunningNote" class="text-red-300/90">
        The running application was left in place because the build stopped before deployment.
      </p>
    </div>

    <div class="space-y-1">
      <div class="flex items-center justify-between text-xs text-muted-foreground">
        <span>Build logs</span>
        <span v-if="build.logTruncated">Truncated to 512 KiB</span>
      </div>
      <pre
        ref="logContainer"
        class="max-h-72 overflow-auto rounded-md border border-border bg-background/80 p-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words text-foreground"
      >{{ build.logs || (isActive ? 'Waiting for build output…' : 'No build logs recorded.') }}</pre>
    </div>
  </div>
</template>
