<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { Check, Copy, KeySquare, Plus, RefreshCw, ShieldAlert, Trash2 } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { copyText } from '@/lib/clipboard'
import {
  createApiKey,
  deleteApiKey,
  listApiKeys,
  revokeApiKey,
  type ApiKeyScope,
  type CreateOperatorApiKeyResult,
  type OperatorApiKey,
} from '@/lib/apiKeys'

const keys = ref<OperatorApiKey[]>([])
const loading = ref(false)
const saving = ref(false)
const revokingId = ref<string | null>(null)
const deletingId = ref<string | null>(null)
const confirmingRevokeId = ref<string | null>(null)
const confirmingDeleteId = ref<string | null>(null)
const listError = ref('')
const formError = ref('')
const actionError = ref('')

const formOpen = ref(false)
const name = ref('')
const scope = ref<ApiKeyScope>('read')
const expirationPreset = ref<string>('90')
const issued = ref<CreateOperatorApiKeyResult | null>(null)
const copiedTarget = ref<string | null>(null)

const busy = computed(() => saving.value || revokingId.value !== null || deletingId.value !== null)
const mcpEndpointUrl = computed(() => {
  if (typeof window === 'undefined' || !window.location?.origin) return '/mcp'
  return `${window.location.origin}/mcp`
})

let active = true
let listController: AbortController | undefined
let copyTimer: ReturnType<typeof setTimeout> | undefined

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function formatDate(iso: string | null, fallback = 'Never') {
  if (!iso) return fallback
  const parsed = new Date(iso)
  if (Number.isNaN(parsed.getTime())) return iso
  return parsed.toLocaleString()
}

function resetForm() {
  name.value = ''
  scope.value = 'read'
  expirationPreset.value = '90'
  formError.value = ''
}

function openCreate() {
  resetForm()
  formOpen.value = true
}

function closeForm() {
  formOpen.value = false
  resetForm()
}

async function copyValue(label: string, text: string) {
  try {
    await copyText(text)
    copiedTarget.value = label
    if (copyTimer) clearTimeout(copyTimer)
    copyTimer = setTimeout(() => {
      if (copiedTarget.value === label) copiedTarget.value = null
    }, 2000)
  } catch (cause) {
    actionError.value = errorMessage(cause)
  }
}

async function refresh() {
  listController?.abort()
  const controller = new AbortController()
  listController = controller
  loading.value = true
  listError.value = ''
  try {
    const items = await listApiKeys(controller.signal)
    if (controller.signal.aborted || !active) return
    keys.value = items
  } catch (cause) {
    if (!controller.signal.aborted && active) {
      listError.value = errorMessage(cause)
    }
  } finally {
    if (listController === controller) loading.value = false
  }
}

async function submit() {
  if (busy.value) return
  formError.value = ''
  actionError.value = ''

  const trimmedName = name.value.trim()
  if (!trimmedName) {
    formError.value = 'Enter a descriptive name for the API key.'
    return
  }

  let expiresInDays: number | null = null
  if (expirationPreset.value !== 'never') {
    const parsed = Number.parseInt(expirationPreset.value, 10)
    if (!Number.isFinite(parsed) || parsed < 1 || parsed > 3650) {
      formError.value = 'Expiration must be between 1 and 3650 days.'
      return
    }
    expiresInDays = parsed
  }

  saving.value = true
  try {
    const created = await createApiKey({
      name: trimmedName,
      scope: scope.value,
      expiresInDays,
    })
    if (!active) return
    issued.value = created
    closeForm()
    await refresh()
  } catch (cause) {
    if (active) formError.value = errorMessage(cause)
  } finally {
    saving.value = false
  }
}

async function confirmRevoke(key: OperatorApiKey) {
  if (busy.value) return
  actionError.value = ''
  revokingId.value = key.id
  try {
    await revokeApiKey(key.id)
    if (!active) return
    confirmingRevokeId.value = null
    if (issued.value?.key.id === key.id) issued.value = null
    await refresh()
  } catch (cause) {
    if (active) actionError.value = errorMessage(cause)
  } finally {
    revokingId.value = null
  }
}

async function confirmDelete(key: OperatorApiKey) {
  if (busy.value) return
  actionError.value = ''
  deletingId.value = key.id
  try {
    await deleteApiKey(key.id)
    if (!active) return
    confirmingDeleteId.value = null
    await refresh()
  } catch (cause) {
    if (active) actionError.value = errorMessage(cause)
  } finally {
    deletingId.value = null
  }
}

onMounted(() => {
  void refresh()
})

onBeforeUnmount(() => {
  active = false
  listController?.abort()
  if (copyTimer) clearTimeout(copyTimer)
})
</script>

<template>
  <section aria-labelledby="api-keys-heading" class="space-y-6">
    <div class="flex flex-wrap items-start justify-between gap-4">
      <div class="space-y-1">
        <h2 id="api-keys-heading" class="text-2xl font-semibold">MCP API keys</h2>
        <p class="text-sm text-muted-foreground">
          Issue independently revocable bearer tokens for Codex and other Streamable HTTP MCP clients.
        </p>
      </div>
      <div class="flex items-center gap-2">
        <Button variant="outline" :disabled="loading" @click="refresh">
          <RefreshCw class="size-4" :class="loading ? 'animate-spin' : ''" aria-hidden="true" /> Refresh
        </Button>
        <Button :disabled="busy" @click="openCreate">
          <Plus class="size-4" aria-hidden="true" /> Create API key
        </Button>
      </div>
    </div>

    <div class="rounded-lg border bg-card p-4 text-sm">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="space-y-0.5">
          <div class="font-medium">Streamable HTTP MCP endpoint</div>
          <code class="text-xs text-muted-foreground">{{ mcpEndpointUrl }}</code>
        </div>
        <Button variant="outline" size="sm" @click="copyValue('endpoint', mcpEndpointUrl)">
          <Check v-if="copiedTarget === 'endpoint'" class="size-4" aria-hidden="true" />
          <Copy v-else class="size-4" aria-hidden="true" />
          {{ copiedTarget === 'endpoint' ? 'Copied' : 'Copy URL' }}
        </Button>
      </div>
    </div>

    <div
      v-if="issued"
      role="status"
      class="space-y-3 rounded-lg border border-amber-500/40 bg-amber-500/10 p-4 text-sm"
    >
      <div class="flex flex-wrap items-start justify-between gap-3">
        <div class="space-y-1">
          <div class="font-semibold">Copy your new API key now — it will not be shown again</div>
          <p class="text-xs text-muted-foreground">
            Key <span class="font-medium text-foreground">{{ issued.key.name }}</span>
            ({{ issued.key.scope === 'write' ? 'Read & write' : 'Read-only' }})
          </p>
        </div>
        <Button variant="ghost" size="sm" @click="issued = null">Dismiss</Button>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <code class="flex-1 break-all rounded border bg-background px-3 py-2 font-mono text-xs" data-testid="issued-api-key-token">{{ issued.token }}</code>
        <Button variant="outline" size="sm" @click="copyValue('token', issued.token)">
          <Check v-if="copiedTarget === 'token'" class="size-4" aria-hidden="true" />
          <Copy v-else class="size-4" aria-hidden="true" />
          {{ copiedTarget === 'token' ? 'Copied' : 'Copy key' }}
        </Button>
      </div>
      <p class="text-xs text-muted-foreground">
        Configure Codex with <code>Authorization: Bearer &lt;key&gt;</code> pointing at <code>{{ mcpEndpointUrl }}</code>.
      </p>
    </div>

    <form
      v-if="formOpen"
      aria-label="Create MCP API key"
      class="space-y-4 rounded-lg border bg-card p-5"
      @submit.prevent="submit"
    >
      <div class="flex items-center justify-between gap-2">
        <h3 class="text-base font-semibold">New MCP API key</h3>
        <Button type="button" variant="ghost" size="sm" :disabled="saving" @click="closeForm">Cancel</Button>
      </div>

      <p v-if="formError" role="alert" class="text-sm text-red-400">{{ formError }}</p>

      <div class="grid gap-4 sm:grid-cols-3">
        <div class="space-y-1.5 sm:col-span-1">
          <Label for="api-key-name">Name</Label>
          <Input
            id="api-key-name"
            v-model="name"
            placeholder="e.g. Codex Prod Reader"
            maxlength="100"
            autocomplete="off"
          />
        </div>

        <div class="space-y-1.5 sm:col-span-1">
          <Label for="api-key-scope">Access scope</Label>
          <select
            id="api-key-scope"
            v-model="scope"
            class="flex h-9 w-full rounded-md border border-input bg-background px-3 py-1 text-sm shadow-xs"
          >
            <option value="read">Read-only (inspect &amp; logs only)</option>
            <option value="write">Read &amp; write (full operator actions)</option>
          </select>
        </div>

        <div class="space-y-1.5 sm:col-span-1">
          <Label for="api-key-expiration">Expiration</Label>
          <select
            id="api-key-expiration"
            v-model="expirationPreset"
            class="flex h-9 w-full rounded-md border border-input bg-background px-3 py-1 text-sm shadow-xs"
          >
            <option value="30">30 days</option>
            <option value="90">90 days</option>
            <option value="365">1 year</option>
            <option value="never">Never expires</option>
          </select>
        </div>
      </div>

      <div class="flex items-center justify-end gap-2">
        <Button type="button" variant="outline" :disabled="saving" @click="closeForm">Cancel</Button>
        <Button type="submit" :disabled="saving">
          {{ saving ? 'Creating…' : 'Create key' }}
        </Button>
      </div>
    </form>

    <p v-if="listError" role="alert" class="text-sm text-red-400">{{ listError }}</p>
    <p v-if="actionError" role="alert" class="text-sm text-red-400">{{ actionError }}</p>

    <div v-if="!loading && keys.length === 0" class="rounded-lg border border-dashed p-8 text-center text-sm text-muted-foreground">
      <KeySquare class="mx-auto mb-2 size-6 opacity-60" aria-hidden="true" />
      No MCP API keys created yet.
    </div>

    <div v-else class="space-y-3">
      <article
        v-for="key in keys"
        :key="key.id"
        class="rounded-lg border bg-card p-4"
      >
        <div class="flex flex-wrap items-start justify-between gap-4">
          <div class="space-y-1">
            <div class="flex flex-wrap items-center gap-2">
              <h3 class="font-medium">{{ key.name }}</h3>
              <span
                class="rounded-full px-2 py-0.5 text-xs font-medium"
                :class="key.scope === 'write'
                  ? 'bg-amber-500/15 text-amber-300'
                  : 'bg-sky-500/15 text-sky-300'"
              >
                {{ key.scope === 'write' ? 'Read & write' : 'Read-only' }}
              </span>
              <span
                class="rounded-full px-2 py-0.5 text-xs font-medium"
                :class="key.status === 'active'
                  ? 'bg-emerald-500/15 text-emerald-300'
                  : 'bg-muted text-muted-foreground'"
              >
                {{ key.status === 'active' ? 'Active' : key.status === 'revoked' ? 'Revoked' : 'Expired' }}
              </span>
            </div>
            <div class="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
              <span>Prefix: <code class="text-foreground">{{ key.keyPrefix }}…</code></span>
              <span>Created: {{ formatDate(key.createdAt) }}</span>
              <span>Expires: {{ formatDate(key.expiresAt, 'Never') }}</span>
              <span>Last used: {{ formatDate(key.lastUsedAt, 'Never used') }}</span>
              <span v-if="key.revokedAt">Revoked: {{ formatDate(key.revokedAt) }}</span>
            </div>
          </div>

          <div class="flex flex-wrap items-center gap-2">
            <template v-if="key.status === 'active'">
              <template v-if="confirmingRevokeId === key.id">
                <Button
                  size="sm"
                  variant="destructive"
                  :disabled="busy"
                  @click="confirmRevoke(key)"
                >
                  {{ revokingId === key.id ? 'Revoking…' : 'Confirm revoke' }}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  :disabled="busy"
                  @click="confirmingRevokeId = null"
                >
                  Cancel
                </Button>
              </template>
              <Button
                v-else
                size="sm"
                variant="outline"
                :disabled="busy"
                @click="confirmingRevokeId = key.id"
              >
                <ShieldAlert class="size-4" aria-hidden="true" /> Revoke
              </Button>
            </template>

            <template v-else>
              <template v-if="confirmingDeleteId === key.id">
                <Button
                  size="sm"
                  variant="destructive"
                  :disabled="busy"
                  @click="confirmDelete(key)"
                >
                  {{ deletingId === key.id ? 'Deleting…' : 'Confirm deletion' }}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  :disabled="busy"
                  @click="confirmingDeleteId = null"
                >
                  Cancel
                </Button>
              </template>
              <Button
                v-else
                size="sm"
                variant="outline"
                :disabled="busy"
                @click="confirmingDeleteId = key.id"
              >
                <Trash2 class="size-4" aria-hidden="true" /> Delete
              </Button>
            </template>
          </div>
        </div>
      </article>
    </div>
  </section>
</template>
