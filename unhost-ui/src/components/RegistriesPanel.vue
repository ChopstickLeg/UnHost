<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { CheckCircle2, KeyRound, Pencil, Plus, RefreshCw, Trash2 } from '@lucide/vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  createRegistry,
  deleteRegistry,
  listRegistries,
  updateRegistry,
  validateRegistry,
  type RegistryCredential,
} from '@/lib/registries'

const registries = ref<RegistryCredential[]>([])
const loading = ref(false)
const saving = ref(false)
const validatingId = ref<string | null>(null)
const removingId = ref<string | null>(null)
const confirmingId = ref<string | null>(null)
const listError = ref('')
const formError = ref('')
const statusById = ref<Record<string, { ok: boolean; message: string }>>({})

const formOpen = ref(false)
const editingId = ref<string | null>(null)
const editingOriginalServer = ref('')
const editingOriginalUsername = ref('')
const name = ref('')
const serverAddress = ref('')
const username = ref('')
const secret = ref('')

const busy = computed(() => saving.value || validatingId.value !== null || removingId.value !== null)
const secretRequired = computed(() =>
  !editingId.value ||
  serverAddress.value.trim() !== editingOriginalServer.value ||
  username.value.trim() !== editingOriginalUsername.value,
)
let active = true
let listController: AbortController | undefined

function errorMessage(cause: unknown) {
  return cause instanceof Error ? cause.message : 'UnHost could not complete this request. Try again.'
}

function resetForm() {
  editingId.value = null
  editingOriginalServer.value = ''
  editingOriginalUsername.value = ''
  name.value = ''
  serverAddress.value = ''
  username.value = ''
  secret.value = ''
  formError.value = ''
}

function openCreate() {
  resetForm()
  formOpen.value = true
}

function openEdit(credential: RegistryCredential) {
  editingId.value = credential.id
  editingOriginalServer.value = credential.serverAddress
  editingOriginalUsername.value = credential.username
  name.value = credential.name
  serverAddress.value = credential.serverAddress
  username.value = credential.username
  secret.value = ''
  formError.value = ''
  formOpen.value = true
}

function closeForm() {
  formOpen.value = false
  resetForm()
}

async function refresh() {
  listController?.abort()
  const controller = new AbortController()
  listController = controller
  loading.value = true
  listError.value = ''
  try {
    const items = await listRegistries(controller.signal)
    if (controller.signal.aborted || !active) return
    registries.value = items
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
  const trimmedName = name.value.trim()
  const trimmedServer = serverAddress.value.trim()
  const trimmedUser = username.value.trim()
  if (!trimmedName || !trimmedServer || !trimmedUser) {
    formError.value = 'Enter a name, registry server address, and username.'
    return
  }
  if (secretRequired.value && !secret.value) {
    formError.value = editingId.value
      ? 'Re-enter the password or access token when changing the server address or username.'
      : 'Enter a password or access token.'
    return
  }

  saving.value = true
  try {
    if (editingId.value) {
      const updated = await updateRegistry(editingId.value, {
        name: trimmedName,
        serverAddress: trimmedServer,
        username: trimmedUser,
        ...(secret.value ? { secret: secret.value } : {}),
      })
      if (!active) return
      statusById.value = {
        ...statusById.value,
        [updated.id]: {
          ok: updated.verified !== false,
          message: updated.validationMessage ?? `Saved changes for ${updated.serverAddress}.`,
        },
      }
    } else {
      const created = await createRegistry({
        name: trimmedName,
        serverAddress: trimmedServer,
        username: trimmedUser,
        secret: secret.value,
      })
      if (!active) return
      statusById.value = {
        ...statusById.value,
        [created.id]: {
          ok: created.verified !== false,
          message: created.validationMessage ?? `Saved credentials for ${created.serverAddress}.`,
        },
      }
    }
    closeForm()
    await refresh()
  } catch (cause) {
    if (active) formError.value = errorMessage(cause)
  } finally {
    saving.value = false
  }
}

async function validate(credential: RegistryCredential) {
  if (busy.value) return
  validatingId.value = credential.id
  try {
    const result = await validateRegistry(credential.id)
    if (!active) return
    statusById.value = {
      ...statusById.value,
      [credential.id]: { ok: result.valid && result.verified !== false, message: result.message },
    }
  } catch (cause) {
    if (!active) return
    statusById.value = {
      ...statusById.value,
      [credential.id]: { ok: false, message: errorMessage(cause) },
    }
  } finally {
    validatingId.value = null
  }
}

async function remove(credential: RegistryCredential) {
  if (busy.value) return
  removingId.value = credential.id
  try {
    await deleteRegistry(credential.id)
    if (!active) return
    confirmingId.value = null
    if (editingId.value === credential.id) closeForm()
    const nextStatus = { ...statusById.value }
    delete nextStatus[credential.id]
    statusById.value = nextStatus
    await refresh()
  } catch (cause) {
    if (active) {
      statusById.value = {
        ...statusById.value,
        [credential.id]: { ok: false, message: errorMessage(cause) },
      }
    }
  } finally {
    removingId.value = null
  }
}

onMounted(() => { void refresh() })
onBeforeUnmount(() => {
  active = false
  listController?.abort()
})
</script>

<template>
  <section aria-labelledby="registries-heading" class="space-y-5">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 id="registries-heading" class="text-3xl font-semibold tracking-tight">Registries</h2>
        <p class="mt-1 text-sm text-muted-foreground">
          Save encrypted credentials for private container registries so Swarm clusters can resolve and pull private images.
        </p>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button variant="outline" :disabled="loading || busy" @click="refresh">
          <RefreshCw aria-hidden="true" /> Refresh registries
        </Button>
        <Button v-if="!formOpen" :disabled="busy" @click="openCreate">
          <Plus aria-hidden="true" /> Add registry
        </Button>
      </div>
    </div>

    <div v-if="formOpen" id="registry-form-panel" class="rounded-xl border border-border bg-card p-5">
      <h3 class="mb-4 text-lg font-semibold">
        {{ editingId ? 'Edit registry credential' : 'Add registry credential' }}
      </h3>
      <form
        :aria-label="editingId ? 'Edit registry credential' : 'Add registry credential'"
        class="space-y-4"
        @submit.prevent="submit"
      >
        <div class="grid gap-4 sm:grid-cols-2">
          <div class="space-y-2">
            <Label for="registry-name">Name</Label>
            <Input
              id="registry-name"
              v-model="name"
              placeholder="GitHub Container Registry"
              required
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="registry-server">Server address</Label>
            <Input
              id="registry-server"
              v-model="serverAddress"
              class="font-mono"
              placeholder="ghcr.io"
              required
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="registry-username">Username</Label>
            <Input
              id="registry-username"
              v-model="username"
              autocomplete="username"
              placeholder="registry-user"
              required
              :disabled="busy"
            />
          </div>
          <div class="space-y-2">
            <Label for="registry-secret">Password or access token</Label>
            <Input
              id="registry-secret"
              v-model="secret"
              type="password"
              autocomplete="new-password"
              :placeholder="secretRequired ? 'Enter password or token' : 'Leave blank to keep stored secret'"
              :required="secretRequired"
              :disabled="busy"
            />
          </div>
        </div>
        <p class="text-xs text-muted-foreground">
          Credentials are validated against the registry before saving. Secrets are encrypted at rest and never shown again.
        </p>
        <p v-if="formError" role="alert" class="text-sm text-red-300">{{ formError }}</p>
        <div class="flex flex-wrap items-center gap-2">
          <Button type="submit" :disabled="busy">
            {{ saving ? 'Validating and saving…' : editingId ? 'Save changes' : 'Save registry' }}
          </Button>
          <Button type="button" variant="ghost" :disabled="busy" @click="closeForm">Cancel</Button>
        </div>
      </form>
    </div>

    <p v-if="listError" role="alert" class="text-sm text-red-300">{{ listError }}</p>
    <p v-if="loading && !registries.length" role="status" class="text-sm text-muted-foreground">Loading registries…</p>
    <p v-else-if="!registries.length && !listError && !formOpen" class="text-sm text-muted-foreground">
      No private registries configured yet. Add a registry credential to deploy private images.
    </p>

    <ul v-if="registries.length" aria-label="Saved registries" class="divide-y divide-border overflow-hidden rounded-xl border border-border bg-card">
      <li v-for="credential in registries" :key="credential.id" class="space-y-3 px-5 py-4">
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div class="min-w-0 space-y-1">
            <div class="flex items-center gap-2">
              <KeyRound class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
              <span class="truncate font-medium">{{ credential.name }}</span>
            </div>
            <p class="text-xs text-muted-foreground">
              <span class="font-mono">{{ credential.serverAddress }}</span> · Username: <span class="font-mono">{{ credential.username }}</span>
            </p>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <Button
              variant="outline"
              size="sm"
              :disabled="busy"
              @click="validate(credential)"
            >
              <CheckCircle2 aria-hidden="true" />
              {{ validatingId === credential.id ? 'Validating…' : 'Validate' }}
            </Button>
            <Button
              variant="outline"
              size="sm"
              :disabled="busy"
              @click="openEdit(credential)"
            >
              <Pencil aria-hidden="true" /> Edit
            </Button>
            <Button
              v-if="confirmingId !== credential.id"
              variant="ghost"
              size="sm"
              class="text-red-300"
              :disabled="busy"
              @click="confirmingId = credential.id"
            >
              <Trash2 aria-hidden="true" /> Remove
            </Button>
          </div>
        </div>

        <div v-if="confirmingId === credential.id" class="flex flex-wrap items-center gap-2 border-t border-border pt-3">
          <p v-if="credential.applicationCount && credential.applicationCount > 0" class="text-sm text-amber-300">
            Cannot remove {{ credential.name }} while it is used by {{ credential.applicationCount }}
            {{ credential.applicationCount === 1 ? 'application' : 'applications' }}.
            Switch those applications to another credential or public access first.
          </p>
          <p v-else class="text-sm text-muted-foreground">
            Remove registry credential {{ credential.name }}?
          </p>
          <Button
            v-if="!credential.applicationCount"
            variant="outline"
            size="sm"
            class="text-red-300"
            :disabled="busy"
            @click="remove(credential)"
          >
            {{ removingId === credential.id ? 'Removing…' : 'Confirm removal' }}
          </Button>
          <Button variant="ghost" size="sm" :disabled="busy" @click="confirmingId = null">Cancel</Button>
        </div>

        <p
          v-if="statusById[credential.id]"
          :role="statusById[credential.id]?.ok ? 'status' : 'alert'"
          class="text-sm"
          :class="statusById[credential.id]?.ok ? 'text-emerald-400' : 'text-red-300'"
        >
          {{ statusById[credential.id]?.message }}
        </p>
      </li>
    </ul>
  </section>
</template>
