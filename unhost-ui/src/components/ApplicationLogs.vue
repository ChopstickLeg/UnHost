<script setup lang="ts">
import { type SwarmTarget } from '@/lib/target'
import { onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import { ArrowDown, RefreshCw, Terminal } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { ApplicationRequestError, followApplicationLogs, maximumLogTail } from '@/lib/applications'
import type { LogEvent } from '@/lib/applications'

const props = defineProps<{ swarmId: SwarmTarget; id: string }>()
const tail = ref<string | number>(100)
const entries = shallowRef<Extract<LogEvent, { kind: 'log' }>[]>([])
const status = ref<'connecting' | 'live' | 'ended' | 'unsupported' | 'error'>('connecting')
const error = ref('')
const warning = ref('')
const tailError = ref('')
const output = ref<HTMLElement | null>(null)
const following = ref(true)

function trackScroll() {
  const element = output.value
  if (element) following.value = element.scrollHeight - element.scrollTop - element.clientHeight <= 12
}

function jumpToBottom() {
  const element = output.value
  following.value = true
  if (element) element.scrollTop = element.scrollHeight
}

watch(entries, () => {
  const element = output.value
  if (element && following.value) element.scrollTop = element.scrollHeight
}, { flush: 'post' })

let connection: AbortController | undefined
const maximumEntries = 2000
const maximumCharacters = 256 * 1024

async function connect() {
  if (connection && status.value === 'connecting') return
  const count = Number(tail.value)
  if (tail.value === '' || !Number.isInteger(count) || count < 0 || count > maximumLogTail) {
    tailError.value = 'Enter a whole number between 0 and ' + maximumLogTail + '.'
    return
  }
  tailError.value = ''
  connection?.abort()
  const controller = new AbortController()
  connection = controller
  following.value = true
  entries.value = []
  let characters = 0
  status.value = 'connecting'
  error.value = ''
  warning.value = ''
  try {
    await followApplicationLogs({ swarmId: props.swarmId, id: props.id, tail: count, signal: controller.signal }, event => {
      if (controller.signal.aborted) return
      if (event.kind === 'ready') {
        status.value = 'live'
      } else if (event.kind === 'warning') {
        warning.value = event.text
      } else {
        const text = event.text.slice(-maximumCharacters)
        const latest = [...entries.value, { ...event, text }]
        characters += text.length
        let discard = 0
        for (const entry of latest) {
          if (latest.length - discard <= maximumEntries && characters <= maximumCharacters) break
          characters -= entry.text.length
          discard++
        }
        entries.value = latest.slice(discard)
      }
    })
    if (!controller.signal.aborted) status.value = 'ended'
  } catch (cause) {
    if (controller.signal.aborted) return
    status.value = cause instanceof ApplicationRequestError && cause.status === 501 ? 'unsupported' : 'error'
    error.value = cause instanceof Error ? cause.message : 'The log connection failed. Reconnect to try again.'
  }
}

onMounted(connect)
onBeforeUnmount(() => connection?.abort())
</script>

<template>
  <section aria-labelledby="application-logs-heading" class="space-y-2 border-t border-border pt-4">
    <div class="overflow-hidden rounded-xl border border-border bg-[#060606]">
      <div class="flex flex-wrap items-center justify-between gap-2 border-b border-border/80 bg-[#0e0e0e] px-3.5 py-2">
        <div class="flex items-center gap-2.5">
          <Terminal aria-hidden="true" class="size-3.5 text-muted-foreground" />
          <h4 id="application-logs-heading" class="font-mono text-xs font-medium tracking-wide text-foreground">
            Logs
          </h4>
          <span
            v-if="status === 'live'"
            role="status"
            class="inline-flex items-center gap-1.5 rounded-full bg-emerald-500/10 px-2 py-0.5 font-mono text-[11px] text-emerald-400"
          >
            <span class="size-1.5 rounded-full bg-emerald-400" aria-hidden="true" />
            Live
          </span>
          <span
            v-else-if="status === 'connecting'"
            role="status"
            class="inline-flex items-center gap-1.5 rounded-full bg-muted px-2 py-0.5 font-mono text-[11px] text-muted-foreground"
          >
            <span class="size-1.5 rounded-full bg-muted-foreground/70" aria-hidden="true" />
            Connecting…
          </span>
          <span
            v-else-if="status === 'ended'"
            role="status"
            class="inline-flex items-center gap-1.5 rounded-full bg-muted px-2 py-0.5 font-mono text-[11px] text-muted-foreground"
          >
            Stream ended
          </span>
          <span
            v-else-if="status === 'unsupported'"
            class="inline-flex items-center gap-1.5 rounded-full bg-amber-500/10 px-2 py-0.5 font-mono text-[11px] text-amber-300"
          >
            Live logs unavailable
          </span>
          <span
            v-else
            class="inline-flex items-center gap-1.5 rounded-full bg-red-500/10 px-2 py-0.5 font-mono text-[11px] text-red-300"
          >
            Disconnected
          </span>
        </div>

        <form aria-label="Reconnect logs" class="flex items-center gap-2" @submit.prevent="connect">
          <Label for="log-tail" class="font-mono text-xs text-muted-foreground">Tail</Label>
          <Input
            id="log-tail"
            v-model="tail"
            class="h-7 w-18 bg-background/80 font-mono text-xs tabular-nums"
            type="number"
            min="0"
            :max="maximumLogTail"
            step="1"
            required
          />
          <Button
            type="submit"
            variant="outline"
            size="sm"
            class="h-7 px-2.5 text-xs"
            :disabled="status === 'connecting'"
          >
            <RefreshCw aria-hidden="true" class="size-3" />
            {{ status === 'connecting' ? 'Connecting…' : 'Reconnect' }}
          </Button>
        </form>
      </div>

      <p v-if="tailError" role="alert" class="border-b border-border/60 bg-red-950/20 px-3.5 py-2 font-mono text-xs text-red-300">
        {{ tailError }}
      </p>
      <p v-if="warning" role="status" class="border-b border-border/60 bg-amber-950/20 px-3.5 py-2 font-mono text-xs text-amber-300">
        {{ warning }}
      </p>
      <p
        v-if="error"
        role="alert"
        class="px-3.5 py-3 font-mono text-xs"
        :class="status === 'unsupported' ? 'text-muted-foreground' : 'text-red-300'"
      >
        {{ error }}
      </p>

      <div v-if="entries.length" class="relative">
        <div
          ref="output"
          role="region"
          aria-label="Application log output"
          tabindex="0"
          class="max-h-96 min-h-48 overflow-auto px-3.5 py-3 font-mono text-xs leading-5 break-words whitespace-pre-wrap text-zinc-200 focus-visible:ring-2 focus-visible:ring-ring/50 focus-visible:outline-none"
          @scroll="trackScroll"
        ><span
            v-for="(entry, index) in entries"
            :key="index"
            :title="entry.stream"
            :class="entry.stream === 'stderr' ? 'text-zinc-300' : 'text-zinc-200'"
          >{{ entry.text }}</span></div>
        <Button
          v-if="!following"
          type="button"
          variant="outline"
          size="sm"
          class="absolute right-3 bottom-3 h-7 bg-[#0e0e0e]/95 px-2.5 font-mono text-xs shadow-sm"
          @click="jumpToBottom"
        >
          <ArrowDown aria-hidden="true" class="size-3" />
          Latest
        </Button>
      </div>
      <div
        v-else-if="status === 'live' || status === 'ended'"
        class="px-3.5 py-6 font-mono text-xs text-muted-foreground"
      >
        No log entries received.
      </div>
    </div>
  </section>
</template>
