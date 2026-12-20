<script setup lang="ts">
import { workspaceLink, type SwarmTarget } from '@/lib/target'
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { useRoute, RouterLink } from 'vue-router'
import { ArrowRight, Globe, RefreshCw, Box } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { listApplications, type Application } from '@/lib/applications'
import { getRoute, removeRoute, saveRoute, type RouteStatus } from '@/lib/caddy'

const props = defineProps<{ swarmId: SwarmTarget }>()
const requestedApp = useRoute().query.app
const apps = ref<Application[]>([])
const selectedId = ref<string>()
const selected = computed(() => apps.value.find(app => app.name === requestedApp)
  ?? (requestedApp ? undefined : (apps.value.find(app => app.id === selectedId.value) ?? apps.value[0])))
const status = ref<RouteStatus>()
const hostname = ref('')
const port = ref<string | number>('')
const error = ref('')
const notice = ref('')
const loading = ref(false)
const saving = ref(false)
const confirming = ref(false)
const busy = computed(() => loading.value || saving.value)
let controller: AbortController | undefined
let disposed = false

function resetSelection(nextId?: string) {
  selectedId.value = nextId
  status.value = undefined
  hostname.value = ''
  port.value = ''
  notice.value = ''
  confirming.value = false
}

async function load(refreshList = false, reset = false) {
  controller?.abort()
  controller = new AbortController()
  const { signal } = controller
  loading.value = true
  error.value = ''
  confirming.value = false
  if (reset) status.value = undefined
  try {
    if (refreshList) {
      const items = await listApplications(props.swarmId, signal)
      if (signal.aborted) return
      apps.value = items.filter(app => app.managed && app.kind === 'web' &&
        !['missing', 'pending', 'removing'].includes(app.rolloutStatus ?? ''))
    }
    const target = selected.value
    if (!target) {
      resetSelection(undefined)
      return
    }
    const switched = target.id !== selectedId.value
    if (switched) resetSelection(target.id)
    const current = await getRoute(props.swarmId, target.name, signal)
    if (signal.aborted) return
    if (switched || !status.value || (hostname.value === (status.value.hostname ?? '') &&
        String(port.value) === String(status.value.port ?? ''))) {
      hostname.value = current.hostname ?? ''
      port.value = current.port ?? ''
    }
    status.value = current
  } catch (cause) {
    if (!signal.aborted) error.value = cause instanceof Error ? cause.message : 'Unable to check the route.'
  } finally {
    if (!signal.aborted) loading.value = false
  }
}

async function update(remove: boolean) {
  const app = selected.value
  if (!app || busy.value) return
  saving.value = true
  notice.value = error.value = ''
  try {
    if (remove) await removeRoute(props.swarmId, app.name, app.id)
    else await saveRoute(props.swarmId, app.name, hostname.value.trim(), Number(port.value), app.id)
    if (disposed) return
    notice.value = remove ? 'Route removed.' : 'Route saved.'
    await load(false, true)
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : 'Unable to update the route.'
  } finally {
    saving.value = false
  }
}

onMounted(() => { void load(true) })
onBeforeUnmount(() => {
  disposed = true
  controller?.abort()
})
</script>

<template>
  <section class="space-y-6" aria-labelledby="routes-heading">
    <header class="flex flex-wrap items-center justify-between gap-3">
      <h2 id="routes-heading" class="text-3xl font-semibold tracking-tight">Public routes</h2>
      <Button variant="outline" :disabled="busy" @click="load(true)">
        <RefreshCw aria-hidden="true" /> Refresh
      </Button>
    </header>
    <p v-if="error" role="alert" class="text-sm text-red-300">{{ error }}</p>
    <p v-if="notice" role="status" class="text-sm">{{ notice }}</p>
    <div v-if="apps.length" class="grid items-start gap-5 lg:grid-cols-[clamp(18rem,25vw,28rem)_minmax(0,1fr)]">
      <nav aria-label="Web applications" class="divide-y overflow-hidden rounded-xl border bg-card">
        <RouterLink v-for="app in apps" :key="app.id" :to="workspaceLink(swarmId, 'routes', app.name)"
          :aria-current="selected?.id === app.id ? 'true' : undefined"
          class="flex items-center gap-3 border-l-2 border-transparent p-4 text-sm hover:bg-muted aria-current:border-foreground aria-current:bg-muted">
          <Box class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          <span class="truncate">{{ app.name }}</span>
        </RouterLink>
      </nav>
      <div v-if="selected && status" class="min-w-0 space-y-6 rounded-xl border bg-card p-5 sm:p-6">
        <div class="flex flex-wrap items-center gap-3 text-lg font-medium">
          <Globe class="size-5 text-muted-foreground" aria-hidden="true" />
          <a v-if="status.configured" :href="'https://' + status.hostname" target="_blank" rel="noopener noreferrer"
            class="break-all underline-offset-4 hover:underline">{{ status.hostname }}</a>
          <span v-else class="text-muted-foreground">No public hostname</span>
          <ArrowRight class="size-4 text-muted-foreground" aria-hidden="true" />
          <span class="break-all">{{ selected.name }}{{ status.port ? ':' + status.port : '' }}</span>
        </div>
        <form class="space-y-4" @submit.prevent="update(false)">
          <p class="text-sm text-muted-foreground">
            Point your DNS records at the pinned Caddy manager (or a load balancer forwarding to it). Caddy serves HTTPS on port 443 and forwards requests to the container.
          </p>
          <div class="grid items-end gap-4 sm:grid-cols-[1fr_9rem_auto]">
            <div class="min-w-0 space-y-2">
              <Label for="hostname">Hostname</Label>
              <Input id="hostname" v-model="hostname" required placeholder="app.example.com" :disabled="busy || confirming" />
            </div>
            <div class="space-y-2">
              <Label for="port">Internal port</Label>
              <Input id="port" v-model="port" required type="number" min="1" max="65535" placeholder="8080" :disabled="busy || confirming" />
            </div>
            <Button type="submit" :disabled="busy || confirming">{{ status.configured ? 'Save changes' : 'Create route' }}</Button>
          </div>
        </form>
        <template v-if="status.configured">
          <dl class="divide-y border-y text-sm">
            <div v-for="check in [
              { label: 'DNS records', error: status.dnsError, value: status.dnsAddresses.join(', ') },
              { label: 'TLS certificate', error: status.certificateError, value: status.httpStatus ? 'Valid' : null },
              { label: 'Manager HTTPS probe', error: status.portError, value: status.httpStatus ? 'HTTP ' + status.httpStatus : null },
            ]" :key="check.label" class="grid gap-2 py-4 sm:grid-cols-[11rem_1fr]">
              <dt class="text-muted-foreground">{{ check.label }}</dt>
              <dd class="break-words [overflow-wrap:anywhere]">
                {{ check.value || (check.error ? '' : 'Not verified') }}
                <p v-if="check.error" class="text-red-300">{{ check.error }}</p>
              </dd>
            </div>
          </dl>
          <div class="flex flex-wrap items-center gap-3">
            <Button v-if="!confirming" variant="outline" class="text-red-300" :disabled="busy" @click="confirming = true">Remove route</Button>
            <template v-else>
              <span class="break-all text-sm">Stop routing {{ status.hostname }} to {{ selected.name }}?</span>
              <Button variant="outline" class="text-red-300" :disabled="busy" @click="update(true)">Confirm removal</Button>
              <Button variant="ghost" :disabled="busy" @click="confirming = false">Cancel</Button>
            </template>
          </div>
        </template>
      </div>
      <p v-else-if="!selected" class="text-sm">This application is unavailable. Select another web application.</p>
    </div>
    <p v-else-if="!loading && !error" class="text-sm text-muted-foreground">
      Only managed web applications can have public routes.
      <RouterLink :to="workspaceLink(swarmId, 'dashboard')" class="text-foreground underline">Deploy a web application</RouterLink>
    </p>
    <p v-if="busy" role="status" class="text-sm text-muted-foreground">{{ loading ? 'Checking routes…' : 'Updating route…' }}</p>
  </section>
</template>
