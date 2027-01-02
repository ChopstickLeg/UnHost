<script setup lang="ts">
import { computed, ref } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { enroll, type Enrollment } from '@/lib/agents'
import { copyText } from '@/lib/clipboard'

const emit = defineEmits<{ close: [], waiting: [id: string] }>()
const label = ref('')
const endpoint = ref(`https://${location.hostname}:8443`)
const issued = ref<Enrollment>()
const pending = ref(false)
const copied = ref(false)
const error = ref('')
const now = ref(Date.now())
useIntervalFn(() => { now.value = Date.now() }, 1000)
const expired = computed(() => issued.value && Date.parse(issued.value.expiresAt) <= now.value)

function quote(value: string) {
  return "'" + value.replaceAll("'", "'\\''") + "'"
}

const command = computed(() => {
  const token = issued.value
  if (!token || expired.value) return ''
  const port = token.internalRegistryLocalPort ?? 5050
  return 'docker volume create --label unhost.ingress.admin=true unhost-caddy-admin &&\n' + [
    `docker run -d --name ${quote('unhost-agent-' + token.clusterId.slice(0, 8))} --restart unless-stopped`,
    '--group-add "$(stat -c %g /var/run/docker.sock)"',
    `-p 127.0.0.1:${port}:${port}`,
    '-v /var/run/docker.sock:/var/run/docker.sock',
    '-v unhost-caddy-admin:/run/unhost-caddy',
    `-v ${quote('unhost-agent-' + token.clusterId + ':/data')}`,
    `-e UNHOST_CONTROL_PLANE_URL=${quote(endpoint.value)}`,
    `-e UNHOST_CA_FINGERPRINT=${quote(token.caFingerprintSha256)}`,
    `-e UNHOST_CA_CERTIFICATE=${quote(token.caCertificateBase64)}`,
    `-e UNHOST_JOIN_TOKEN=${quote(token.token)}`,
    `-e UNHOST_REGISTRY_PROXY_LISTEN=${quote('0.0.0.0:' + port)}`,
    'unhost-agent:local',
  ].join(' \\' + '\n  ')
})

async function generate() {
  if (pending.value) return
  error.value = ''
  try {
    const url = new URL(endpoint.value)
    if (url.protocol !== 'https:' || url.username || url.password || url.href !== url.origin + '/') throw new Error()
    endpoint.value = url.origin
  } catch {
    error.value = 'Enter an HTTPS host and port without a path or credentials.'
    return
  }
  pending.value = true
  try {
    issued.value = await enroll(label.value, endpoint.value)
    copied.value = false
    emit('waiting', issued.value.clusterId)
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : 'Unable to create a token.'
  } finally {
    pending.value = false
  }
}

async function copy() {
  error.value = ''
  try {
    await copyText(command.value)
    copied.value = true
  } catch {
    error.value = 'Select and copy the command manually.'
  }
}
</script>

<template>
  <form class="space-y-4 rounded-xl border bg-card p-5 text-sm" @submit.prevent="generate">
    <h3 class="text-lg font-semibold">Connect a remote host</h3>
    <p class="text-muted-foreground">Use a Linux host with Docker. For an existing swarm, run the agent on a manager.</p>
    <div v-if="!issued || expired" class="grid max-w-3xl gap-4 sm:grid-cols-2">
      <div class="space-y-2">
        <Label for="agent-label">Name (optional)</Label>
        <Input id="agent-label" v-model="label" placeholder="Production" :disabled="pending" />
      </div>
      <div class="space-y-2">
        <Label for="agent-url">Control plane URL</Label>
        <Input id="agent-url" v-model="endpoint" type="url" required :disabled="pending" />
        <p class="text-muted-foreground">Use the HTTPS address and port reachable from this host (TCP 8443 by default). UnHost automatically adds this host or IP to its gRPC TLS certificate.</p>
      </div>
    </div>
    <p v-if="expired" role="status">The token expired. Generate a new command to try again.</p>
    <template v-else-if="issued">
      <p>On the remote host, build the agent from the UnHost repository root.</p>
      <pre class="overflow-x-auto rounded bg-muted p-3 text-xs">docker build -f Dockerfile.agent -t unhost-agent:local .</pre>
      <p>Run this command on the same host. Keep the single-use token private. It expires {{ new Date(issued.expiresAt).toLocaleString() }}.</p>
      <pre class="overflow-x-auto rounded bg-muted p-3 text-xs"><code>{{ command }}</code></pre>
      <p role="status" class="text-muted-foreground">Waiting for the agent to enroll…</p>
    </template>
    <p v-if="error" role="alert" class="text-red-300">{{ error }}</p>
    <div class="flex gap-2">
      <Button v-if="!issued || expired" type="submit" :disabled="pending">Generate command</Button>
      <Button v-else type="button" @click="copy">{{ copied ? 'Copied' : 'Copy command' }}</Button>
      <Button type="button" variant="outline" :disabled="pending" @click="emit('close')">{{ issued ? 'Close' : 'Cancel' }}</Button>
    </div>
  </form>
</template>
