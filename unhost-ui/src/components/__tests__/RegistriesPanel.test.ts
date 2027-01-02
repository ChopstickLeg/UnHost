import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import RegistriesPanel from '../RegistriesPanel.vue'
import type { InternalRegistryStatus, RegistryCredential } from '@/lib/registries'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()

const ghcr: RegistryCredential = {
  id: 'reg-1',
  name: 'GHCR Prod',
  serverAddress: 'ghcr.io',
  username: 'deploy-bot',
  createdAt: 1700000000000,
  updatedAt: 1700000000000,
}

const defaultInternalStatus: InternalRegistryStatus = {
  enabled: true,
  provisioned: true,
  running: true,
  healthy: true,
  state: 'running',
  error: null,
  localPort: 5050,
  publicHostname: null,
  manageCaddyRoute: true,
  caddyRouteActive: false,
  caddyRouteError: null,
  effectiveHost: '127.0.0.1:5050',
  accessMode: 'loopback-and-agent-tunnel',
  username: 'unhost',
  retentionKeepCount: 5,
  autoGcEnabled: true,
  gcIntervalHours: 24,
  diskUsageBytes: 24 * 1024 * 1024,
  repositoryCount: 2,
  imageCount: 6,
  lastGcAt: null,
  lastGcStatus: null,
  lastGcSummary: null,
  lastGcManifestsDeleted: null,
  lastGcReclaimedBytes: null,
  agents: [
    {
      clusterId: 'remote-1',
      label: 'EU Production',
      hostname: 'eu-mgr-1',
      connected: true,
      registryProxyEnabled: true,
      registryProxyPort: 5050,
      accessible: true,
      accessMode: 'agent-grpc-tunnel',
      note: null,
    },
  ],
}

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

it('creates, validates, edits without exposing secrets, and removes a registry credential', async () => {
  fetchMock
    .mockResolvedValueOnce(Response.json([]))
    .mockResolvedValueOnce(Response.json(defaultInternalStatus))
  const wrapper = mount(RegistriesPanel)
  await flushPromises()

  expect(wrapper.text()).toContain('UnHost internal container registry')
  expect(wrapper.text()).toContain('127.0.0.1:5050')
  expect(wrapper.text()).toContain('EU Production')
  expect(wrapper.text()).toContain('gRPC tunnel :5050')
  expect(wrapper.text()).toContain('No private registries configured yet.')
  await wrapper.findAll('button').find(b => b.text().includes('Add registry'))!.trigger('click')

  const form = wrapper.get('form[aria-label="Add registry credential"]')
  await form.get('#registry-name').setValue('GHCR Prod')
  await form.get('#registry-server').setValue('ghcr.io')
  await form.get('#registry-username').setValue('deploy-bot')
  await form.get('#registry-secret').setValue('ghp_secret_value')

  fetchMock
    .mockResolvedValueOnce(Response.json({ detail: 'Authentication failed for registry ghcr.io.' }, { status: 422 }))
  await form.trigger('submit')
  await flushPromises()
  expect(form.get('[role="alert"]').text()).toBe('Authentication failed for registry ghcr.io.')

  fetchMock
    .mockResolvedValueOnce(Response.json(ghcr, { status: 201 }))
    .mockResolvedValueOnce(Response.json([ghcr]))
  await form.trigger('submit')
  await flushPromises()

  expect(wrapper.text()).toContain('GHCR Prod')
  expect(wrapper.text()).toContain('ghcr.io')
  expect(wrapper.text()).toContain('deploy-bot')
  expect(wrapper.text()).not.toContain('ghp_secret_value')

  // Validate returns an actionable expired error
  fetchMock.mockResolvedValueOnce(
    Response.json({ detail: 'Authentication failed for registry ghcr.io. Token expired.' }, { status: 422 }),
  )
  await wrapper.findAll('button').find(b => b.text().includes('Validate'))!.trigger('click')
  await flushPromises()
  expect(wrapper.get('[role="alert"]').text()).toContain('Token expired.')

  // Edit opens with blank password input; changing username requires re-entering secret
  await wrapper.findAll('button').find(b => b.text().includes('Edit'))!.trigger('click')
  const editForm = wrapper.get('form[aria-label="Edit registry credential"]')
  expect((editForm.get('#registry-secret').element as HTMLInputElement).value).toBe('')
  await editForm.get('#registry-username').setValue('deploy-bot-2')
  await editForm.trigger('submit')
  await flushPromises()
  expect(editForm.get('[role="alert"]').text()).toContain('Re-enter the password or access token')

  // Changing name only works without re-entering secret
  await editForm.get('#registry-username').setValue('deploy-bot')
  await editForm.get('#registry-name').setValue('GHCR Main')
  const updated = { ...ghcr, name: 'GHCR Main' }
  fetchMock
    .mockResolvedValueOnce(Response.json(updated))
    .mockResolvedValueOnce(Response.json([updated]))
  await editForm.trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith(
    '/api/registries/reg-1',
    expect.objectContaining({
      method: 'PUT',
      body: JSON.stringify({ name: 'GHCR Main', serverAddress: 'ghcr.io', username: 'deploy-bot' }),
    }),
  )

  // Remove requires confirmation
  await wrapper.findAll('button').find(b => b.text().includes('Remove'))!.trigger('click')
  fetchMock
    .mockResolvedValueOnce(new Response(null, { status: 204 }))
    .mockResolvedValueOnce(Response.json([]))
  await wrapper.findAll('button').find(b => b.text().includes('Confirm removal'))!.trigger('click')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/registries/reg-1', expect.objectContaining({ method: 'DELETE' }))
  expect(wrapper.text()).toContain('No private registries configured yet.')
})

it('blocks removal confirmation when a registry credential is in use by applications', async () => {
  fetchMock
    .mockResolvedValueOnce(Response.json([{ ...ghcr, applicationCount: 2 }]))
    .mockResolvedValueOnce(Response.json(defaultInternalStatus))
  const wrapper = mount(RegistriesPanel)
  await flushPromises()

  await wrapper.findAll('button').find(b => b.text().includes('Remove'))!.trigger('click')
  expect(wrapper.text()).toContain('Cannot remove GHCR Prod while it is used by 2 applications.')
  expect(wrapper.findAll('button').some(b => b.text().includes('Confirm removal'))).toBe(false)
})

it('configures internal registry HTTPS hostname and triggers garbage collection', async () => {
  fetchMock
    .mockResolvedValueOnce(Response.json([]))
    .mockResolvedValueOnce(Response.json(defaultInternalStatus))
  const wrapper = mount(RegistriesPanel)
  await flushPromises()

  // Configure HTTPS domain + retention
  await wrapper.findAll('button').find(b => b.text().includes('Configure'))!.trigger('click')
  const configForm = wrapper.get('form[aria-label="Configure internal registry"]')
  await configForm.get('#internal-registry-hostname').setValue('registry.example.com')
  await configForm.get('#internal-registry-retention').setValue('8')

  const updatedInternal: InternalRegistryStatus = {
    ...defaultInternalStatus,
    publicHostname: 'registry.example.com',
    effectiveHost: 'registry.example.com',
    accessMode: 'https-domain',
    caddyRouteActive: true,
    retentionKeepCount: 8,
  }
  fetchMock.mockResolvedValueOnce(Response.json(updatedInternal))
  await configForm.trigger('submit')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/registries/internal',
    expect.objectContaining({
      method: 'PUT',
      body: JSON.stringify({
        enabled: true,
        localPort: 5050,
        publicHostname: 'registry.example.com',
        manageCaddyRoute: true,
        retentionKeepCount: 8,
        autoGcEnabled: true,
        gcIntervalHours: 24,
      }),
    }),
  )
  expect(wrapper.text()).toContain('registry.example.com')
  expect(wrapper.text()).toContain('Direct HTTPS (all clusters & workers)')

  // Run garbage collection
  fetchMock
    .mockResolvedValueOnce(Response.json({
      succeeded: true,
      manifestsDeleted: 3,
      protectedDigests: 4,
      repositoriesScanned: 2,
      reclaimedBytes: 12 * 1024 * 1024,
      diskUsageBytes: 12 * 1024 * 1024,
      summary: 'Removed 3 expired manifests across 2 repositories (protected 4 active/rollback digests).',
      completedAt: 1700000005000,
    }))
    .mockResolvedValueOnce(Response.json({
      ...updatedInternal,
      lastGcAt: 1700000005000,
      lastGcStatus: 'succeeded',
      lastGcManifestsDeleted: 3,
    }))

  await wrapper.findAll('button').find(b => b.text().includes('Run garbage collection'))!.trigger('click')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith('/api/registries/internal/gc', expect.objectContaining({ method: 'POST' }))
  expect(wrapper.text()).toContain('Removed 3 expired manifests')
  expect(wrapper.text()).toContain('Reclaimed 12.0 MiB')
})
