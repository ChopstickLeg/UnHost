import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ApiKeysPanel from '../ApiKeysPanel.vue'
import type { OperatorApiKey } from '@/lib/apiKeys'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()

const activeKey: OperatorApiKey = {
  id: 'key-1',
  name: 'Codex Operator',
  keyPrefix: 'unhost_AbCdEfGh',
  scope: 'write',
  status: 'active',
  createdAt: '2026-12-30T22:00:00Z',
  expiresAt: '2027-03-30T22:00:00Z',
  revokedAt: null,
  lastUsedAt: null,
}

const revokedKey: OperatorApiKey = {
  ...activeKey,
  status: 'revoked',
  revokedAt: '2026-12-30T22:05:00Z',
}

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

it('creates, shows token once, revokes, and deletes an MCP API key', async () => {
  fetchMock.mockResolvedValueOnce(Response.json([]))
  const wrapper = mount(ApiKeysPanel)
  await flushPromises()

  expect(wrapper.text()).toContain('No MCP API keys created yet.')

  await wrapper.findAll('button').find(b => b.text().includes('Create API key'))!.trigger('click')
  const form = wrapper.get('form[aria-label="Create MCP API key"]')
  await form.get('#api-key-name').setValue('Codex Operator')
  await form.get('#api-key-scope').setValue('write')
  await form.get('#api-key-expiration').setValue('90')

  fetchMock
    .mockResolvedValueOnce(Response.json({ key: activeKey, token: 'unhost_AbCdEfGhSecretTokenValue123' }, { status: 201 }))
    .mockResolvedValueOnce(Response.json([activeKey]))
  await form.trigger('submit')
  await flushPromises()

  expect(wrapper.get('[data-testid="issued-api-key-token"]').text()).toBe('unhost_AbCdEfGhSecretTokenValue123')
  expect(wrapper.text()).toContain('Codex Operator')
  expect(wrapper.text()).toContain('unhost_AbCdEfGh…')
  expect(wrapper.text()).toContain('Read & write')

  // Revoke clears the one-time token banner and updates status
  await wrapper.findAll('button').find(b => b.text().includes('Revoke'))!.trigger('click')
  fetchMock
    .mockResolvedValueOnce(Response.json(revokedKey))
    .mockResolvedValueOnce(Response.json([revokedKey]))
  await wrapper.findAll('button').find(b => b.text().includes('Confirm revoke'))!.trigger('click')
  await flushPromises()

  expect(wrapper.find('[data-testid="issued-api-key-token"]').exists()).toBe(false)
  expect(wrapper.text()).toContain('Revoked')

  // Delete removes the revoked key
  await wrapper.findAll('button').find(b => b.text().includes('Delete'))!.trigger('click')
  fetchMock
    .mockResolvedValueOnce(new Response(null, { status: 204 }))
    .mockResolvedValueOnce(Response.json([]))
  await wrapper.findAll('button').find(b => b.text().includes('Confirm deletion'))!.trigger('click')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith('/api/api-keys/key-1', expect.objectContaining({ method: 'DELETE' }))
  expect(wrapper.text()).toContain('No MCP API keys created yet.')
})

it('supports non-expiring read-only keys', async () => {
  const readOnlyKey: OperatorApiKey = {
    ...activeKey,
    id: 'key-2',
    name: 'Codex Reader',
    scope: 'read',
    expiresAt: null,
  }
  fetchMock.mockResolvedValueOnce(Response.json([]))
  const wrapper = mount(ApiKeysPanel)
  await flushPromises()

  await wrapper.findAll('button').find(b => b.text().includes('Create API key'))!.trigger('click')
  const form = wrapper.get('form[aria-label="Create MCP API key"]')
  await form.get('#api-key-name').setValue('Codex Reader')
  await form.get('#api-key-scope').setValue('read')
  await form.get('#api-key-expiration').setValue('never')

  fetchMock
    .mockResolvedValueOnce(Response.json({ key: readOnlyKey, token: 'unhost_ReadOnlyToken123' }, { status: 201 }))
    .mockResolvedValueOnce(Response.json([readOnlyKey]))
  await form.trigger('submit')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/api-keys',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ name: 'Codex Reader', scope: 'read', expiresInDays: null }),
    }),
  )
  expect(wrapper.text()).toContain('Read-only')
  expect(wrapper.text()).toContain('Expires: Never')
})

it('validates empty key name and displays server errors', async () => {
  fetchMock.mockResolvedValueOnce(Response.json([]))
  const wrapper = mount(ApiKeysPanel)
  await flushPromises()

  await wrapper.findAll('button').find(b => b.text().includes('Create API key'))!.trigger('click')
  const form = wrapper.get('form[aria-label="Create MCP API key"]')
  await form.trigger('submit')
  await flushPromises()
  expect(form.get('[role="alert"]').text()).toBe('Enter a descriptive name for the API key.')

  await form.get('#api-key-name').setValue('Server Fail Key')
  fetchMock.mockResolvedValueOnce(Response.json({ detail: 'Unable to persist key.' }, { status: 500 }))
  await form.trigger('submit')
  await flushPromises()
  expect(form.get('[role="alert"]').text()).toBe('Unable to persist key.')
})
