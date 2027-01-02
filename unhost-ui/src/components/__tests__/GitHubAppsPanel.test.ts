import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import { createMemoryHistory, createRouter } from 'vue-router'
import GitHubAppsPanel from '../GitHubAppsPanel.vue'
import * as githubLib from '@/lib/github'
import type { GitHubAppConnection, GitHubRepository, GitHubWebhookDelivery } from '@/lib/github'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()

const sampleApp: GitHubAppConnection = {
  id: 'app-conn-1',
  gitHubAppId: 123456,
  name: 'unhost-prod',
  slug: 'unhost-prod',
  ownerLogin: 'acme-org',
  ownerType: 'Organization',
  htmlUrl: 'https://github.com/apps/unhost-prod',
  installUrl: 'https://github.com/apps/unhost-prod/installations/new',
  webhookUrl: 'https://unhost.example.com/api/webhooks/github/app-conn-1',
  publicBaseUrl: 'https://unhost.example.com',
  installations: [
    {
      installationId: 9901,
      accountLogin: 'acme-org',
      accountType: 'Organization',
      repositorySelection: 'selected',
      htmlUrl: 'https://github.com/organizations/acme-org/settings/installations/9901',
      suspendedAt: null,
      syncedAt: 1700000000000,
    },
  ],
  linkedApplicationCount: 0,
  createdAt: 1700000000000,
  updatedAt: 1700000000000,
}

const sampleRepos: GitHubRepository[] = [
  {
    id: 42,
    installationId: 9901,
    name: 'web-app',
    fullName: 'acme-org/web-app',
    private: true,
    htmlUrl: 'https://github.com/acme-org/web-app',
    cloneUrl: 'https://github.com/acme-org/web-app.git',
    defaultBranch: 'main',
    archived: false,
    disabled: false,
  },
]

const sampleDeliveries: GitHubWebhookDelivery[] = [
  {
    id: 'del-row-1',
    deliveryId: 'gh-del-1',
    eventName: 'push',
    repositoryId: 42,
    repositoryFullName: 'acme-org/web-app',
    ref: 'refs/heads/main',
    branchName: 'main',
    commitSha: 'abcdef0123456789abcdef0123456789abcdef01',
    pusher: 'octocat',
    outcome: 'triggered',
    detail: 'Started 1 build.',
    triggeredBuildIds: ['build-1'],
    receivedAt: 1700000005000,
  },
]

function makeRouter(initialPath = '/github') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/github', name: 'github', component: { template: '<div />' } }],
  })
  void router.push(initialPath)
  return router
}

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => {
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

it('starts the GitHub App manifest creation flow and submits the manifest form', async () => {
  const submitSpy = vi.spyOn(githubLib, 'submitGitHubManifestForm').mockImplementation(() => undefined)
  const router = makeRouter('/github')
  await router.isReady()

  fetchMock.mockResolvedValueOnce(Response.json([]))
  const wrapper = mount(GitHubAppsPanel, { global: { plugins: [router] } })
  await flushPromises()

  expect(wrapper.text()).toContain('No GitHub Apps connected yet.')

  const form = wrapper.get('form[aria-label="Create GitHub App via Manifest"]')
  await form.get('#github-app-name').setValue('unhost-prod')
  await form.get('#github-app-org').setValue('acme-org')
  await form.get('#github-app-public-url').setValue('https://unhost.example.com')

  fetchMock.mockResolvedValueOnce(
    Response.json({
      state: 'state-123',
      submissionUrl: 'https://github.com/organizations/acme-org/settings/apps/new?state=state-123',
      manifestJson: '{"name":"unhost-prod"}',
      webhookUrl: 'https://unhost.example.com/api/webhooks/github/route-1',
      expiresAt: 1700003600000,
    }),
  )

  await form.trigger('submit')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/github/apps/manifest',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({
        name: 'unhost-prod',
        organization: 'acme-org',
        publicBaseUrl: 'https://unhost.example.com',
      }),
    }),
  )
  expect(submitSpy).toHaveBeenCalledWith(
    'https://github.com/organizations/acme-org/settings/apps/new?state=state-123',
    '{"name":"unhost-prod"}',
  )
})

it('lists connected apps, syncs installations, inspects repositories and webhook deliveries, and removes an app', async () => {
  const router = makeRouter('/github?connected=app-conn-1')
  await router.isReady()

  fetchMock.mockResolvedValueOnce(Response.json([sampleApp]))
  const wrapper = mount(GitHubAppsPanel, { global: { plugins: [router] } })
  await flushPromises()

  expect(wrapper.get('[role="status"]').text()).toContain('GitHub App created and connected')
  expect(wrapper.text()).toContain('unhost-prod')
  expect(wrapper.text()).toContain('@acme-org')
  expect(wrapper.text()).toContain('https://unhost.example.com/api/webhooks/github/app-conn-1')

  // Sync installations
  fetchMock.mockResolvedValueOnce(Response.json(sampleApp))
  await wrapper.findAll('button').find(b => b.text().includes('Sync installations'))!.trigger('click')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/github/apps/app-conn-1/sync', expect.objectContaining({ method: 'POST' }))

  // Browse repositories
  fetchMock.mockResolvedValueOnce(Response.json(sampleRepos))
  await wrapper.findAll('button').find(b => b.text().includes('Repositories'))!.trigger('click')
  await flushPromises()
  expect(wrapper.text()).toContain('acme-org/web-app')

  // View webhook deliveries
  fetchMock.mockResolvedValueOnce(Response.json(sampleDeliveries))
  await wrapper.findAll('button').find(b => b.text().includes('Webhook log'))!.trigger('click')
  await flushPromises()
  expect(wrapper.text()).toContain('Started 1 build.')
  expect(wrapper.text()).toContain('abcdef0')

  // Remove with confirmation
  await wrapper.findAll('button').find(b => b.text().includes('Remove'))!.trigger('click')
  fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))
  await wrapper.findAll('button').find(b => b.text().includes('Confirm remove'))!.trigger('click')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/github/apps/app-conn-1', expect.objectContaining({ method: 'DELETE' }))
  expect(wrapper.text()).toContain('No GitHub Apps connected yet.')
})
