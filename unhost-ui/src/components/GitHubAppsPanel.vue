<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import {
  Check,
  Copy,
  ExternalLink,
  FolderGit2,
  GitBranch,
  History,
  Plus,
  RefreshCw,
  Trash2,
  Webhook,
} from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { copyText } from '@/lib/clipboard'
import {
  createGitHubAppManifest,
  deleteGitHubApp,
  listGitHubApps,
  listGitHubRepositories,
  listGitHubWebhookDeliveries,
  submitGitHubManifestForm,
  syncGitHubAppInstallations,
  type GitHubAppConnection,
  type GitHubRepository,
  type GitHubWebhookDelivery,
} from '@/lib/github'

const route = useRoute()
const router = useRouter()

const apps = ref<GitHubAppConnection[]>([])
const loading = ref(false)
const loadError = ref('')
const notice = ref('')
const actionError = ref('')

const createOpen = ref(false)
const appName = ref('unhost-deployer')
const organization = ref('')
const publicBaseUrl = ref(typeof window !== 'undefined' ? window.location.origin : '')
const creating = ref(false)
const createError = ref('')

const syncingId = ref<string | null>(null)
const confirmingDeleteId = ref<string | null>(null)
const deletingId = ref<string | null>(null)
const copiedWebhookId = ref<string | null>(null)

const expandedReposAppId = ref<string | null>(null)
const reposByApp = ref<Record<string, GitHubRepository[]>>({})
const reposLoadingId = ref<string | null>(null)
const reposError = ref('')

const expandedDeliveriesAppId = ref<string | null>(null)
const deliveriesByApp = ref<Record<string, GitHubWebhookDelivery[]>>({})
const deliveriesLoadingId = ref<string | null>(null)
const deliveriesError = ref('')

let active = true
let listController: AbortController | undefined
let copyTimer: ReturnType<typeof setTimeout> | undefined

function message(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this GitHub request. Try again.'
}

function formatTimestamp(ms: number) {
  return new Date(ms).toLocaleString()
}

function outcomeClass(outcome: string) {
  if (outcome === 'triggered' || outcome === 'ping' || outcome === 'synced') return 'border-emerald-500/30 text-emerald-300'
  if (outcome === 'queued' || outcome === 'partial_failure') return 'border-amber-500/30 text-amber-300'
  if (outcome === 'failed') return 'border-red-500/30 text-red-300'
  return 'border-border text-muted-foreground'
}

async function refresh(silent = false) {
  listController?.abort()
  const controller = new AbortController()
  listController = controller
  if (!silent) loading.value = true
  loadError.value = ''
  try {
    const items = await listGitHubApps(controller.signal)
    if (!controller.signal.aborted && active) {
      apps.value = items
      if (!items.length) createOpen.value = true
    }
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      loadError.value = message(cause)
    }
  } finally {
    if (listController === controller) loading.value = false
  }
}

async function startManifestFlow() {
  if (creating.value) return
  createError.value = ''
  actionError.value = ''
  const trimmedName = appName.value.trim()
  const trimmedUrl = publicBaseUrl.value.trim()
  if (!trimmedName) {
    createError.value = 'Enter a name for the GitHub App.'
    return
  }
  if (!trimmedUrl) {
    createError.value = 'Enter the public URL where GitHub can reach UnHost.'
    return
  }

  creating.value = true
  try {
    const manifest = await createGitHubAppManifest({
      name: trimmedName,
      organization: organization.value.trim() || null,
      publicBaseUrl: trimmedUrl,
    })
    if (!active) return
    submitGitHubManifestForm(manifest.submissionUrl, manifest.manifestJson)
  } catch (cause) {
    if (active) {
      createError.value = message(cause)
      creating.value = false
    }
  }
}

async function syncInstallations(app: GitHubAppConnection) {
  if (syncingId.value) return
  syncingId.value = app.id
  actionError.value = ''
  notice.value = ''
  try {
    const updated = await syncGitHubAppInstallations(app.id)
    if (!active) return
    apps.value = apps.value.map(item => (item.id === updated.id ? updated : item))
    notice.value = `Synced ${updated.installations.length} installation${updated.installations.length === 1 ? '' : 's'} for ${updated.name}.`
    if (expandedReposAppId.value === app.id) {
      await loadRepositories(updated)
    }
  } catch (cause) {
    if (active) actionError.value = message(cause)
  } finally {
    syncingId.value = null
  }
}

async function confirmDelete(app: GitHubAppConnection) {
  if (deletingId.value) return
  deletingId.value = app.id
  actionError.value = ''
  notice.value = ''
  try {
    await deleteGitHubApp(app.id)
    if (!active) return
    confirmingDeleteId.value = null
    apps.value = apps.value.filter(item => item.id !== app.id)
    notice.value = `Removed GitHub App '${app.name}'.`
  } catch (cause) {
    if (active) actionError.value = message(cause)
  } finally {
    deletingId.value = null
  }
}

async function copyWebhookUrl(app: GitHubAppConnection) {
  clearTimeout(copyTimer)
  try {
    await copyText(app.webhookUrl)
    copiedWebhookId.value = app.id
    copyTimer = setTimeout(() => {
      if (copiedWebhookId.value === app.id) copiedWebhookId.value = null
    }, 2000)
  } catch {
    actionError.value = 'Could not copy webhook URL. Select and copy it manually.'
  }
}

async function toggleRepositories(app: GitHubAppConnection) {
  if (expandedReposAppId.value === app.id) {
    expandedReposAppId.value = null
    reposError.value = ''
    return
  }
  expandedReposAppId.value = app.id
  await loadRepositories(app)
}

async function loadRepositories(app: GitHubAppConnection) {
  reposLoadingId.value = app.id
  reposError.value = ''
  try {
    const items = await listGitHubRepositories(app.id)
    if (active) {
      reposByApp.value = { ...reposByApp.value, [app.id]: items }
    }
  } catch (cause) {
    if (active) reposError.value = message(cause)
  } finally {
    if (reposLoadingId.value === app.id) reposLoadingId.value = null
  }
}

async function toggleDeliveries(app: GitHubAppConnection) {
  if (expandedDeliveriesAppId.value === app.id) {
    expandedDeliveriesAppId.value = null
    deliveriesError.value = ''
    return
  }
  expandedDeliveriesAppId.value = app.id
  await loadDeliveries(app)
}

async function loadDeliveries(app: GitHubAppConnection) {
  deliveriesLoadingId.value = app.id
  deliveriesError.value = ''
  try {
    const items = await listGitHubWebhookDeliveries(app.id, 30)
    if (active) {
      deliveriesByApp.value = { ...deliveriesByApp.value, [app.id]: items }
    }
  } catch (cause) {
    if (active) deliveriesError.value = message(cause)
  } finally {
    if (deliveriesLoadingId.value === app.id) deliveriesLoadingId.value = null
  }
}

function handleReturnQueryParams() {
  const connected = typeof route.query.connected === 'string' ? route.query.connected : ''
  const installed = typeof route.query.installed === 'string' ? route.query.installed : ''
  const queryError = typeof route.query.error === 'string' ? route.query.error : ''

  if (queryError) {
    actionError.value = queryError
  } else if (connected) {
    notice.value = 'GitHub App created and connected to UnHost. Click "Install on GitHub" below to grant repository access.'
  } else if (installed) {
    notice.value = 'GitHub App installation synced. You can now link repositories and enable push-to-deploy on any application.'
  }

  if (connected || installed || queryError) {
    void router.replace({ name: 'github' })
  }
}

onMounted(() => {
  handleReturnQueryParams()
  void refresh()
})

onBeforeUnmount(() => {
  active = false
  listController?.abort()
  clearTimeout(copyTimer)
})
</script>

<template>
  <section aria-labelledby="github-heading" class="space-y-5">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div class="space-y-1">
        <h2 id="github-heading" class="text-3xl font-semibold tracking-tight">GitHub Apps</h2>
        <p class="text-sm text-muted-foreground">
          Connect private GitHub Apps to access repositories without personal access tokens and trigger verified push deployments.
        </p>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button variant="outline" :disabled="loading" @click="refresh()">
          <RefreshCw aria-hidden="true" /> Refresh
        </Button>
        <Button @click="createOpen = !createOpen">
          <Plus v-if="!createOpen" aria-hidden="true" /> {{ createOpen ? 'Hide setup form' : 'Create GitHub App' }}
        </Button>
      </div>
    </div>

    <p v-if="notice" role="status" class="rounded-lg border border-emerald-500/30 bg-emerald-500/10 px-4 py-2.5 text-sm text-emerald-200">
      {{ notice }}
    </p>
    <p v-if="actionError" role="alert" class="rounded-lg border border-red-500/30 bg-red-500/10 px-4 py-2.5 text-sm text-red-200">
      {{ actionError }}
    </p>
    <p v-if="loadError" role="alert" class="text-sm text-red-300">{{ loadError }}</p>

    <form
      v-if="createOpen"
      aria-label="Create GitHub App via Manifest"
      class="space-y-4 rounded-xl border border-border bg-card p-5"
      @submit.prevent="startManifestFlow"
    >
      <div class="space-y-1">
        <h3 class="text-base font-semibold">Create a new GitHub App</h3>
        <p class="text-xs text-muted-foreground">
          UnHost redirects you to GitHub with a pre-filled manifest requesting read-only repository contents and push webhooks.
          After creating the app on GitHub, you will be redirected back here automatically.
        </p>
      </div>

      <div class="grid gap-4 sm:grid-cols-3">
        <div class="space-y-1.5">
          <Label for="github-app-name">GitHub App name</Label>
          <Input
            id="github-app-name"
            v-model="appName"
            maxlength="34"
            placeholder="unhost-deployer"
            required
            :disabled="creating"
          />
          <p class="text-xs text-muted-foreground">Must be unique across GitHub (up to 34 characters).</p>
        </div>

        <div class="space-y-1.5">
          <Label for="github-app-org">GitHub organization (optional)</Label>
          <Input
            id="github-app-org"
            v-model="organization"
            placeholder="Leave blank for personal account"
            :disabled="creating"
          />
          <p class="text-xs text-muted-foreground">Private apps can only be installed on their owning account or org.</p>
        </div>

        <div class="space-y-1.5">
          <Label for="github-app-public-url">UnHost public URL</Label>
          <Input
            id="github-app-public-url"
            v-model="publicBaseUrl"
            class="font-mono text-xs"
            placeholder="https://unhost.example.com"
            required
            :disabled="creating"
          />
          <p class="text-xs text-muted-foreground">GitHub sends callbacks and push webhooks to this URL.</p>
        </div>
      </div>

      <p v-if="createError" role="alert" class="text-sm text-red-300">{{ createError }}</p>

      <div class="flex flex-wrap items-center gap-2">
        <Button type="submit" :disabled="creating">
          <ExternalLink class="size-4" aria-hidden="true" />
          {{ creating ? 'Redirecting to GitHub…' : 'Create GitHub App on GitHub' }}
        </Button>
        <Button v-if="apps.length" type="button" variant="ghost" :disabled="creating" @click="createOpen = false">
          Cancel
        </Button>
      </div>
    </form>

    <p v-if="loading && !apps.length" role="status" class="text-sm text-muted-foreground">
      Loading connected GitHub Apps…
    </p>

    <div v-else-if="!apps.length && !loadError" class="rounded-xl border border-dashed border-border p-8 text-center text-sm text-muted-foreground">
      No GitHub Apps connected yet. Create one above to link repositories and enable verified push-to-deploy webhooks.
    </div>

    <ul v-else aria-label="Connected GitHub Apps" class="space-y-4">
      <li v-for="app in apps" :key="app.id" class="space-y-4 rounded-xl border border-border bg-card p-5">
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div class="min-w-0 space-y-1">
            <div class="flex flex-wrap items-center gap-2">
              <GitBranch class="size-4 text-muted-foreground" aria-hidden="true" />
              <h3 class="text-lg font-semibold">{{ app.name }}</h3>
              <span class="rounded-full border border-border px-2 py-0.5 font-mono text-[11px] text-muted-foreground">
                #{{ app.gitHubAppId }}
              </span>
              <span class="rounded-full border border-border px-2 py-0.5 text-[11px] text-muted-foreground">
                @{{ app.ownerLogin }} · {{ app.ownerType }}
              </span>
              <span
                class="rounded-full border px-2 py-0.5 text-[11px]"
                :class="app.installations.length ? 'border-emerald-500/30 text-emerald-300' : 'border-amber-500/30 text-amber-300'"
              >
                {{ app.installations.length
                  ? `${app.installations.length} ${app.installations.length === 1 ? 'installation' : 'installations'}`
                  : 'Not installed yet' }}
              </span>
              <span class="rounded-full border border-border px-2 py-0.5 text-[11px] text-muted-foreground">
                {{ app.linkedApplicationCount }} linked {{ app.linkedApplicationCount === 1 ? 'app' : 'apps' }}
              </span>
            </div>

            <div class="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
              <Webhook class="size-3.5 shrink-0" aria-hidden="true" />
              <code class="break-all text-foreground">{{ app.webhookUrl }}</code>
              <button
                type="button"
                class="inline-flex items-center gap-1 rounded px-1.5 py-0.5 text-xs underline hover:text-foreground"
                @click="copyWebhookUrl(app)"
              >
                <Check v-if="copiedWebhookId === app.id" class="size-3 text-emerald-400" aria-hidden="true" />
                <Copy v-else class="size-3" aria-hidden="true" />
                {{ copiedWebhookId === app.id ? 'Copied' : 'Copy' }}
              </button>
            </div>
          </div>

          <div class="flex flex-wrap items-center gap-2">
            <a
              :href="app.installUrl"
              class="inline-flex h-8 items-center gap-1.5 rounded-md border border-input bg-background px-3 text-xs font-medium hover:bg-accent hover:text-accent-foreground"
            >
              <ExternalLink class="size-3.5" aria-hidden="true" />
              {{ app.installations.length ? 'Manage repos on GitHub' : 'Install on GitHub' }}
            </a>
            <Button
              type="button"
              variant="outline"
              size="sm"
              :disabled="syncingId === app.id"
              @click="syncInstallations(app)"
            >
              <RefreshCw class="size-3.5" aria-hidden="true" />
              {{ syncingId === app.id ? 'Syncing…' : 'Sync installations' }}
            </Button>
            <Button
              type="button"
              variant="outline"
              size="sm"
              @click="toggleRepositories(app)"
            >
              <FolderGit2 class="size-3.5" aria-hidden="true" />
              {{ expandedReposAppId === app.id ? 'Hide repos' : 'Repositories' }}
            </Button>
            <Button
              type="button"
              variant="outline"
              size="sm"
              @click="toggleDeliveries(app)"
            >
              <History class="size-3.5" aria-hidden="true" />
              {{ expandedDeliveriesAppId === app.id ? 'Hide deliveries' : 'Webhook log' }}
            </Button>
            <Button
              v-if="confirmingDeleteId !== app.id"
              type="button"
              variant="ghost"
              size="sm"
              class="text-red-300"
              :disabled="deletingId === app.id"
              @click="confirmingDeleteId = app.id"
            >
              <Trash2 class="size-3.5" aria-hidden="true" /> Remove
            </Button>
          </div>
        </div>

        <div v-if="app.installations.length" class="flex flex-wrap gap-2 border-t border-border pt-3 text-xs">
          <span
            v-for="inst in app.installations"
            :key="inst.installationId"
            class="inline-flex items-center gap-1.5 rounded-md border border-border bg-muted/30 px-2.5 py-1"
          >
            <span class="font-medium">{{ inst.accountLogin }}</span>
            <span class="text-muted-foreground">({{ inst.repositorySelection }} repos)</span>
            <span v-if="inst.suspendedAt" class="text-red-300">· suspended</span>
          </span>
        </div>

        <div
          v-if="confirmingDeleteId === app.id"
          class="flex flex-wrap items-center gap-2 rounded-md border border-border bg-muted/30 p-3 text-xs"
        >
          <span class="text-muted-foreground">
            Remove GitHub App '{{ app.name }}' from UnHost? You can also uninstall or delete it in GitHub settings.
          </span>
          <Button
            type="button"
            variant="outline"
            size="sm"
            class="text-red-300"
            :disabled="deletingId === app.id"
            @click="confirmDelete(app)"
          >
            {{ deletingId === app.id ? 'Removing…' : 'Confirm remove' }}
          </Button>
          <Button type="button" variant="ghost" size="sm" :disabled="deletingId === app.id" @click="confirmingDeleteId = null">
            Cancel
          </Button>
        </div>

        <div v-if="expandedReposAppId === app.id" class="space-y-2 border-t border-border pt-3 text-xs">
          <div class="flex items-center justify-between">
            <span class="font-medium text-muted-foreground">Accessible repositories</span>
            <button type="button" class="underline hover:text-foreground" @click="loadRepositories(app)">Refresh</button>
          </div>
          <p v-if="reposLoadingId === app.id" role="status" class="text-muted-foreground">Loading repositories from GitHub…</p>
          <p v-else-if="reposError" role="alert" class="text-red-300">{{ reposError }}</p>
          <p v-else-if="!(reposByApp[app.id]?.length)" class="text-muted-foreground">
            No repositories accessible yet. Click "Install on GitHub" above to grant access to one or more repositories.
          </p>
          <ul v-else class="grid gap-2 sm:grid-cols-2 lg:grid-cols-3">
            <li
              v-for="repo in reposByApp[app.id]"
              :key="repo.id"
              class="flex items-center justify-between gap-2 rounded-md border border-border bg-background/50 px-3 py-2"
            >
              <div class="min-w-0">
                <p class="truncate font-mono font-medium">{{ repo.fullName }}</p>
                <p class="text-[11px] text-muted-foreground">default: {{ repo.defaultBranch }}</p>
              </div>
              <span class="shrink-0 rounded-full border border-border px-2 py-0.5 text-[10px] text-muted-foreground">
                {{ repo.private ? 'Private' : 'Public' }}
              </span>
            </li>
          </ul>
        </div>

        <div v-if="expandedDeliveriesAppId === app.id" class="space-y-2 border-t border-border pt-3 text-xs">
          <div class="flex items-center justify-between">
            <span class="font-medium text-muted-foreground">Recent verified webhook deliveries</span>
            <button type="button" class="underline hover:text-foreground" @click="loadDeliveries(app)">Refresh</button>
          </div>
          <p v-if="deliveriesLoadingId === app.id" role="status" class="text-muted-foreground">Loading webhook deliveries…</p>
          <p v-else-if="deliveriesError" role="alert" class="text-red-300">{{ deliveriesError }}</p>
          <p v-else-if="!(deliveriesByApp[app.id]?.length)" class="text-muted-foreground">
            No verified webhooks received for this app yet.
          </p>
          <ul v-else class="divide-y divide-border overflow-hidden rounded-md border border-border bg-background/40">
            <li v-for="item in deliveriesByApp[app.id]" :key="item.id" class="space-y-1 px-3 py-2">
              <div class="flex flex-wrap items-center justify-between gap-2">
                <div class="flex flex-wrap items-center gap-1.5">
                  <span class="rounded-full border px-2 py-0.5 text-[11px] capitalize" :class="outcomeClass(item.outcome)">
                    {{ item.outcome.replace(/_/g, ' ') }}
                  </span>
                  <code class="text-foreground">{{ item.eventName }}</code>
                  <span v-if="item.repositoryFullName" class="font-mono text-muted-foreground">
                    {{ item.repositoryFullName }}<template v-if="item.branchName">@{{ item.branchName }}</template>
                  </span>
                  <code v-if="item.commitSha" class="text-muted-foreground">{{ item.commitSha.slice(0, 7) }}</code>
                </div>
                <span class="text-muted-foreground">{{ formatTimestamp(item.receivedAt) }}</span>
              </div>
              <p v-if="item.detail" class="text-muted-foreground">{{ item.detail }}</p>
            </li>
          </ul>
        </div>
      </li>
    </ul>
  </section>
</template>
