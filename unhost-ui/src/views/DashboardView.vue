<script setup lang="ts">
import { computed, ref, shallowRef } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import { Archive, Boxes, GitBranch, KeyRound, KeySquare, Network, Server, Waypoints, LogOut } from '@lucide/vue'
import PublicRoutes from '@/components/PublicRoutes.vue'
import BrandMark from '@/components/BrandMark.vue'
import ApiKeysPanel from '@/components/ApiKeysPanel.vue'
import ApplicationsPanel from '@/components/ApplicationsPanel.vue'
import BackupsPanel from '@/components/BackupsPanel.vue'
import GitHubAppsPanel from '@/components/GitHubAppsPanel.vue'
import RegistriesPanel from '@/components/RegistriesPanel.vue'
import RemoteSwarms from '@/components/RemoteSwarms.vue'
import LocalClusterPanel from '@/components/LocalClusterPanel.vue'
import { Button } from '@/components/ui/button'
import { logout } from '@/lib/auth'
import { session } from '@/lib/session'
import { workspaceLink } from '@/lib/target'
import type { LocalCluster } from '@/lib/cluster'

const route = useRoute()
const remote = computed(() => {
  const { agent, swarm } = route.params
  return typeof agent === 'string' && typeof swarm === 'string' ? { agent, swarm } : null
})
const navigation = [
  { name: 'dashboard', label: 'Applications', icon: Boxes },
  { name: 'routes', label: 'Public routes', icon: Waypoints },
  { name: 'registries', label: 'Registries', icon: KeyRound },
  { name: 'github', label: 'GitHub', icon: GitBranch },
  { name: 'backups', label: 'Backups', icon: Archive },
  { name: 'api-keys', label: 'API keys', icon: KeySquare },
  { name: 'cluster', label: 'Local cluster', icon: Network },
  { name: 'remote', label: 'Remote swarms', icon: Server },
]
function destination(name: string) {
  return remote.value && (name === 'dashboard' || name === 'routes')
    ? workspaceLink(remote.value, name) : { name }
}
const router = useRouter()
const pending = ref(false)
const error = ref('')
const cluster = shallowRef<LocalCluster | null>(null)
const swarmId = computed(() =>
  cluster.value?.state === 'manager' && cluster.value.imported ? cluster.value.swarmId : null,
)

async function signOut() {
  if (pending.value) return
  pending.value = true
  error.value = ''
  try {
    await logout()
    session.value = { kind: 'signed-out' }
    await router.replace({ name: 'login' })
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : 'Unable to sign out. Please try again.'
  } finally {
    pending.value = false
  }
}
</script>

<template>
  <div v-if="session.kind === 'signed-in'" class="min-h-svh">
    <header class="border-b bg-card">
      <div class="flex flex-wrap items-center gap-x-8 px-4 sm:px-7 xl:px-10">
        <RouterLink
          :to="{ name: 'dashboard' }"
          class="inline-flex h-16 items-center rounded-md outline-none focus-visible:ring-3 focus-visible:ring-ring/50"
        >
          <BrandMark />
        </RouterLink>
        <nav aria-label="Workspace" class="order-last flex w-full flex-wrap justify-between gap-x-4 gap-y-1 2xl:order-none 2xl:w-auto 2xl:flex-nowrap 2xl:gap-5">
          <RouterLink v-for="item in navigation" :key="item.name" :to="destination(item.name)"
            class="flex h-12 items-center gap-2 whitespace-nowrap border-b-2 text-xs font-medium hover:text-foreground sm:text-sm 2xl:h-16"
            :class="route.name === destination(item.name).name ? 'border-foreground' : 'border-transparent text-muted-foreground'">
            <component :is="item.icon" class="hidden size-4 sm:block" aria-hidden="true" />
            {{ item.label }}
          </RouterLink>
        </nav>
        <div class="ml-auto flex min-w-0 flex-1 justify-end items-center gap-3">
          <span class="truncate text-sm text-muted-foreground">{{ session.operator.email }}</span>
          <Button variant="ghost" class="shrink-0" :disabled="pending" @click="signOut">
            <LogOut aria-hidden="true" /> {{ pending ? 'Signing out…' : 'Sign out' }}
          </Button>
        </div>
      </div>
    </header>
    <main class="space-y-6 px-4 py-6 sm:px-7 xl:px-10 xl:py-9">
      <p v-if="error" role="alert" class="text-sm text-red-300">{{ error }}</p>
      <h1 class="sr-only">Dashboard</h1>
      <template v-if="remote">
        <div class="flex flex-wrap items-center gap-3 text-sm">
          <Server class="size-4" aria-hidden="true" />
          <span class="break-all font-medium">Remote swarm {{ remote.swarm }}</span>
          <RouterLink class="underline" :to="{ name: 'remote' }">Switch swarm</RouterLink>
          <RouterLink class="underline" :to="{ name: route.name === 'remote-routes' ? 'routes' : 'dashboard' }">Use local cluster</RouterLink>
        </div>
        <PublicRoutes v-if="route.name === 'remote-routes'" :key="`${remote.agent}:${remote.swarm}:${route.fullPath}`" :swarm-id="remote" />
        <ApplicationsPanel v-else :key="`${remote.agent}:${remote.swarm}:apps`" :swarm-id="remote" :cluster="null" />
      </template>
      <RemoteSwarms v-else-if="route.name === 'remote'" />
      <RegistriesPanel v-else-if="route.name === 'registries'" />
      <GitHubAppsPanel v-else-if="route.name === 'github'" />
      <BackupsPanel v-else-if="route.name === 'backups'" />
      <ApiKeysPanel v-else-if="route.name === 'api-keys'" />
      <PublicRoutes v-else-if="swarmId && route.name === 'routes'" :key="swarmId + ':' + route.fullPath" :swarm-id="swarmId" />
      <ApplicationsPanel v-else-if="swarmId && route.name === 'dashboard'" :key="swarmId" :swarm-id="swarmId" :cluster="cluster" />
      <section v-else-if="cluster && !swarmId && route.name !== 'cluster'" aria-labelledby="applications-heading" class="space-y-3">
        <h2 id="applications-heading" class="text-2xl font-semibold">{{ route.name === 'routes' ? 'Public routes' : 'Applications' }}</h2>
        <p class="text-sm text-muted-foreground">
          Initialize or import the local Swarm cluster below to manage applications and public routes.
        </p>
      </section>
      <LocalClusterPanel v-if="!remote && route.name !== 'remote' && route.name !== 'registries' && route.name !== 'github' && route.name !== 'backups' && route.name !== 'api-keys'" :hidden-panel="!!swarmId && route.name !== 'cluster'" v-show="!swarmId || route.name === 'cluster'" @cluster="cluster = $event" />
    </main>
  </div>
</template>
