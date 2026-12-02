<script setup lang="ts">
import { computed, ref, shallowRef } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import BrandMark from '@/components/BrandMark.vue'
import ApplicationsPanel from '@/components/ApplicationsPanel.vue'
import LocalClusterPanel from '@/components/LocalClusterPanel.vue'
import { Button } from '@/components/ui/button'
import { logout } from '@/lib/auth'
import { session } from '@/lib/session'
import type { LocalCluster } from '@/lib/cluster'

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
    <header class="border-b border-border">
      <div class="mx-auto flex max-w-6xl items-center justify-between gap-4 px-6 py-4">
        <RouterLink
          :to="{ name: 'dashboard' }"
          class="inline-flex rounded-md outline-none focus-visible:ring-3 focus-visible:ring-ring/50"
        >
          <BrandMark />
        </RouterLink>
        <div class="flex min-w-0 items-center gap-4">
          <span class="truncate text-sm text-muted-foreground">{{ session.operator.email }}</span>
          <Button variant="ghost" class="shrink-0" :disabled="pending" @click="signOut">
            {{ pending ? 'Signing out…' : 'Sign out' }}
          </Button>
        </div>
      </div>
    </header>
    <main class="mx-auto max-w-6xl space-y-10 px-6 py-10">
      <p v-if="error" role="alert" class="text-sm text-red-300">{{ error }}</p>
      <h1 class="sr-only">Dashboard</h1>
      <ApplicationsPanel v-if="swarmId" :key="swarmId" :swarm-id="swarmId" :cluster="cluster" />
      <section v-else aria-labelledby="applications-heading" class="space-y-3">
        <h2 id="applications-heading" class="text-2xl font-semibold">Applications</h2>
        <p class="text-sm text-muted-foreground">
          Initialize or import the local Swarm cluster below to manage applications.
        </p>
      </section>
      <LocalClusterPanel @cluster="cluster = $event" />
    </main>
  </div>
</template>
