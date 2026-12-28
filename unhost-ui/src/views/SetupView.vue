<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import BrandMark from '@/components/BrandMark.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { getSetupComplete, setup } from '@/lib/auth'
import {
  formatBytes,
  listRestoreSnapshots,
  restoreFromS3,
  type BackupSnapshot,
} from '@/lib/backups'
import { session } from '@/lib/session'

const router = useRouter()
const mode = ref<'create' | 'restore'>('create')

// New installation form
const email = ref('')
const password = ref('')
const bootstrapSecret = ref('')
const pending = ref(false)
const error = ref('')

// Restore from S3 form
const restoreBootstrapSecret = ref('')
const bucket = ref('')
const region = ref('us-east-1')
const endpointUrl = ref('')
const prefix = ref('')
const accessKeyId = ref('')
const secretAccessKey = ref('')
const forcePathStyle = ref(false)
const snapshots = ref<BackupSnapshot[] | null>(null)
const selectedSnapshotKey = ref('')
const passphrase = ref('')
const restorePending = ref(false)
const restoreError = ref('')
const restoreStatus = ref('')

let active = true
onBeforeUnmount(() => {
  active = false
})

watch(
  [bucket, region, endpointUrl, prefix, accessKeyId, secretAccessKey, forcePathStyle],
  () => {
    if (snapshots.value !== null || selectedSnapshotKey.value !== '') {
      snapshots.value = null
      selectedSnapshotKey.value = ''
      restoreStatus.value = ''
    }
  },
)

async function createAccount() {
  if (pending.value) return
  pending.value = true
  error.value = ''
  try {
    await setup({
      kind: 'setup',
      email: email.value.trim(),
      password: password.value,
      bootstrapSecret: bootstrapSecret.value,
    })
    session.value = { kind: 'signed-out' }
    await router.replace({ name: 'login', query: { created: '1' } })
  } catch (cause) {
    error.value =
      cause instanceof Error ? cause.message : 'Unable to create your account. Please try again.'
  } finally {
    pending.value = false
  }
}

async function fetchRestoreSnapshots() {
  if (restorePending.value) return
  restorePending.value = true
  restoreError.value = ''
  restoreStatus.value = ''
  snapshots.value = null
  selectedSnapshotKey.value = ''
  try {
    const items = await listRestoreSnapshots({
      bootstrapSecret: restoreBootstrapSecret.value,
      bucket: bucket.value.trim(),
      region: region.value.trim(),
      endpointUrl: endpointUrl.value.trim() || null,
      prefix: prefix.value.trim() || null,
      accessKeyId: accessKeyId.value.trim(),
      secretAccessKey: secretAccessKey.value,
      forcePathStyle: forcePathStyle.value,
    })
    if (!active) return
    snapshots.value = items
    selectedSnapshotKey.value = items[0]?.key ?? ''
    if (items.length === 0) {
      restoreError.value = 'Connected to S3, but no UnHost backup files (.uhbk) were found at this location.'
    } else {
      restoreStatus.value = `Found ${items.length} encrypted backup ${items.length === 1 ? 'snapshot' : 'snapshots'}.`
    }
  } catch (cause) {
    if (active) {
      restoreError.value = cause instanceof Error ? cause.message : 'Unable to connect to S3.'
    }
  } finally {
    restorePending.value = false
  }
}

async function runRestore() {
  if (restorePending.value) return
  if (!selectedSnapshotKey.value) {
    restoreError.value = 'Select a backup snapshot to restore.'
    return
  }
  if (!passphrase.value) {
    restoreError.value = 'Enter the backup encryption passphrase.'
    return
  }

  restorePending.value = true
  restoreError.value = ''
  restoreStatus.value = ''
  try {
    const result = await restoreFromS3({
      bootstrapSecret: restoreBootstrapSecret.value,
      bucket: bucket.value.trim(),
      region: region.value.trim(),
      endpointUrl: endpointUrl.value.trim() || null,
      prefix: prefix.value.trim() || null,
      accessKeyId: accessKeyId.value.trim(),
      secretAccessKey: secretAccessKey.value,
      forcePathStyle: forcePathStyle.value,
      objectKey: selectedSnapshotKey.value,
      passphrase: passphrase.value,
    })
    if (!active) return
    restoreStatus.value = result.message
    if (!result.restartRequired) {
      restorePending.value = false
      return
    }

    const deadline = Date.now() + 60_000
    await new Promise((resolve) => setTimeout(resolve, 1200))
    while (active && Date.now() < deadline) {
      try {
        const complete = await getSetupComplete()
        if (complete) {
          session.value = { kind: 'signed-out' }
          await router.replace({ name: 'login', query: { restored: '1' } })
          return
        }
      } catch {
        // Container is restarting to activate the restored state.
      }
      await new Promise((resolve) => setTimeout(resolve, 1000))
    }
    if (active) {
      restoreError.value = 'Restore was staged, but UnHost did not respond within 60 seconds. Reload this page once the container finishes restarting.'
      restorePending.value = false
    }
  } catch (cause) {
    if (active) {
      restoreError.value = cause instanceof Error ? cause.message : 'Unable to restore backup.'
      restorePending.value = false
    }
  }
}

function switchMode(next: 'create' | 'restore') {
  mode.value = next
  error.value = ''
  restoreError.value = ''
  restoreStatus.value = ''
}
</script>

<template>
  <main class="flex min-h-svh items-center justify-center px-6 py-12">
    <div class="w-full" :class="mode === 'restore' ? 'max-w-lg' : 'max-w-sm'">
      <BrandMark class="mb-8" />
      <h1 class="text-2xl font-semibold">
        {{ mode === 'create' ? 'Set up UnHost' : 'Restore UnHost from S3' }}
      </h1>

      <template v-if="mode === 'create'">
        <p class="mt-2 text-sm text-muted-foreground">Create your operator account.</p>
        <form class="mt-6 flex flex-col gap-5" :aria-busy="pending" @submit.prevent="createAccount">
          <div>
            <Label for="email" class="mb-2">Email</Label>
            <Input
              id="email"
              v-model="email"
              type="email"
              autocomplete="username"
              required
              :disabled="pending"
            />
          </div>
          <div>
            <Label for="password" class="mb-2">Password</Label>
            <Input
              id="password"
              v-model="password"
              type="password"
              autocomplete="new-password"
              aria-describedby="password-hint"
              minlength="6"
              required
              :disabled="pending"
            />
            <p id="password-hint" class="mt-2 text-sm leading-5 text-muted-foreground">
              Use at least 6 characters with uppercase, lowercase, a number, and a symbol.
            </p>
          </div>
          <div>
            <Label for="setup-key" class="mb-2">Setup key</Label>
            <Input
              id="setup-key"
              v-model="bootstrapSecret"
              type="password"
              autocomplete="off"
              aria-describedby="setup-key-hint"
              required
              :disabled="pending"
            />
            <p id="setup-key-hint" class="mt-2 text-sm leading-5 text-muted-foreground">
              Enter the bootstrap secret configured for this instance.
            </p>
          </div>
          <p v-if="error" role="alert" class="text-sm text-red-300">{{ error }}</p>
          <Button type="submit" class="w-full" :disabled="pending">{{
            pending ? 'Please wait…' : 'Create account'
          }}</Button>
        </form>
        <div class="mt-6 border-t border-border pt-4 text-center text-sm text-muted-foreground">
          Recovering an existing control plane?
          <button
            type="button"
            class="ml-1 font-medium text-foreground underline underline-offset-4 hover:text-foreground/80"
            :disabled="pending"
            @click="switchMode('restore')"
          >
            Restore from S3 backup
          </button>
        </div>
      </template>

      <template v-else>
        <p class="mt-2 text-sm text-muted-foreground">
          Connect to your S3 backup bucket to restore the control-plane database, encryption keys, and agent CA onto this host.
        </p>
        <form
          aria-label="Restore control plane from S3"
          class="mt-6 flex flex-col gap-4"
          :aria-busy="restorePending"
          @submit.prevent="snapshots?.length ? runRestore() : fetchRestoreSnapshots()"
        >
          <div>
            <Label for="restore-setup-key" class="mb-1.5">Setup key</Label>
            <Input
              id="restore-setup-key"
              v-model="restoreBootstrapSecret"
              type="password"
              autocomplete="off"
              required
              :disabled="restorePending"
            />
          </div>

          <div class="grid gap-4 sm:grid-cols-2">
            <div>
              <Label for="restore-bucket" class="mb-1.5">Bucket</Label>
              <Input
                id="restore-bucket"
                v-model="bucket"
                class="font-mono"
                placeholder="unhost-backups"
                required
                :disabled="restorePending"
              />
            </div>
            <div>
              <Label for="restore-region" class="mb-1.5">Region</Label>
              <Input
                id="restore-region"
                v-model="region"
                class="font-mono"
                placeholder="us-east-1"
                required
                :disabled="restorePending"
              />
            </div>
            <div>
              <Label for="restore-endpoint" class="mb-1.5">Endpoint URL (optional)</Label>
              <Input
                id="restore-endpoint"
                v-model="endpointUrl"
                class="font-mono"
                placeholder="https://s3.example.com"
                :disabled="restorePending"
              />
            </div>
            <div>
              <Label for="restore-prefix" class="mb-1.5">Key prefix (optional)</Label>
              <Input
                id="restore-prefix"
                v-model="prefix"
                class="font-mono"
                placeholder="control-plane/prod"
                :disabled="restorePending"
              />
            </div>
            <div>
              <Label for="restore-access-key" class="mb-1.5">Access key ID</Label>
              <Input
                id="restore-access-key"
                v-model="accessKeyId"
                class="font-mono"
                autocomplete="off"
                required
                :disabled="restorePending"
              />
            </div>
            <div>
              <Label for="restore-secret-key" class="mb-1.5">Secret access key</Label>
              <Input
                id="restore-secret-key"
                v-model="secretAccessKey"
                type="password"
                autocomplete="off"
                required
                :disabled="restorePending"
              />
            </div>
          </div>

          <label class="flex items-center gap-2 text-xs text-muted-foreground">
            <input
              id="restore-path-style"
              v-model="forcePathStyle"
              type="checkbox"
              class="size-4 rounded border-border"
              :disabled="restorePending"
            />
            Use path-style S3 URLs
          </label>

          <Button
            type="button"
            variant="outline"
            :disabled="restorePending"
            @click="fetchRestoreSnapshots"
          >
            {{ restorePending && !snapshots?.length ? 'Connecting to S3…' : 'Test connection & list backups' }}
          </Button>

          <template v-if="snapshots && snapshots.length">
            <div class="space-y-2">
              <Label>Select backup snapshot</Label>
              <ul class="divide-y divide-border rounded-md border border-border">
                <li
                  v-for="snapshot in snapshots"
                  :key="snapshot.key"
                  class="flex items-center justify-between gap-3 px-3 py-2 text-xs"
                >
                  <label class="flex min-w-0 cursor-pointer items-center gap-2">
                    <input
                      v-model="selectedSnapshotKey"
                      type="radio"
                      name="restore-snapshot"
                      :value="snapshot.key"
                      :disabled="restorePending"
                    />
                    <span class="truncate font-mono">{{ snapshot.fileName }}</span>
                  </label>
                  <span class="shrink-0 text-muted-foreground">
                    {{ formatBytes(snapshot.sizeBytes) }} · {{ new Date(snapshot.lastModifiedUtc).toLocaleString() }}
                  </span>
                </li>
              </ul>
            </div>

            <div>
              <Label for="restore-passphrase" class="mb-1.5">Backup encryption passphrase</Label>
              <Input
                id="restore-passphrase"
                v-model="passphrase"
                type="password"
                autocomplete="off"
                required
                :disabled="restorePending"
              />
            </div>

            <Button type="submit" class="w-full" :disabled="restorePending">
              {{ restorePending ? 'Restoring and restarting…' : 'Restore control plane' }}
            </Button>
          </template>

          <p v-if="restoreStatus" role="status" class="text-sm text-emerald-400">{{ restoreStatus }}</p>
          <p v-if="restoreError" role="alert" class="text-sm text-red-300">{{ restoreError }}</p>
        </form>

        <div class="mt-6 border-t border-border pt-4 text-center text-sm text-muted-foreground">
          Setting up a brand-new installation instead?
          <button
            type="button"
            class="ml-1 font-medium text-foreground underline underline-offset-4 hover:text-foreground/80"
            :disabled="restorePending"
            @click="switchMode('create')"
          >
            Create operator account
          </button>
        </div>
      </template>
    </div>
  </main>
</template>
