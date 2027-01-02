import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ApplicationGitBuild from '../ApplicationGitBuild.vue'
import ApplicationsPanel from '../ApplicationsPanel.vue'
import { Select } from '@/components/ui/select'
import type { Application } from '@/lib/applications'
import type { LocalCluster } from '@/lib/cluster'
import type { GitBuild, GitBuildSummary } from '@/lib/gitBuilds'
import type { RegistryCredential } from '@/lib/registries'

enableAutoUnmount(afterEach)

const fetchMock = vi.fn<typeof fetch>()
const cluster: LocalCluster = {
  state: 'manager', imported: true, swarmId: 'swarm-1', engineVersion: '28.5.0', nodes: [],
}
const registry: RegistryCredential = {
  id: 'reg-1',
  name: 'Local Registry',
  serverAddress: 'http://localhost:5000',
  username: 'pusher',
  createdAt: 1000,
  updatedAt: 1000,
  applicationCount: 1,
}

function makeSseResponse(events: Array<{ event: string; data: unknown }>): Response {
  const payload = events
    .map(e => `event: ${e.event}\ndata: ${JSON.stringify(e.data)}\n\n`)
    .join('')
  const encoder = new TextEncoder()
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      controller.enqueue(encoder.encode(payload))
      controller.close()
    },
  })
  return new Response(stream, {
    status: 200,
    headers: { 'Content-Type': 'text/event-stream' },
  })
}

const baseApp: Application = {
  id: 'svc-1',
  name: 'web-app',
  managed: true,
  kind: 'web',
  version: 5,
  image: 'localhost:5000/org/web-app@sha256:1111111111111111111111111111111111111111111111111111111111111111',
  digest: 'sha256:1111111111111111111111111111111111111111111111111111111111111111',
  desiredReplicas: 1,
  runningReplicas: 1,
  rolloutStatus: 'ready',
  rolloutMessage: null,
  taskErrors: [],
  registryCredentialId: 'reg-1',
  gitSource: {
    repositoryUrl: 'https://github.com/org/web-app.git',
    defaultRef: 'main',
    dockerfilePath: 'Dockerfile',
    buildContext: '.',
    targetRepository: 'localhost:5000/org/web-app',
    registryCredentialId: 'reg-1',
    hasGitCredentials: true,
    gitUsername: 'git-bot',
    createdAt: 1000,
    updatedAt: 1000,
  },
}

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => vi.unstubAllGlobals())

it('builds a commit revision from Git source, streams live logs, and emits deployed on success', async () => {
  const started: GitBuild = {
    id: 'build-1',
    swarmId: 'swarm-1',
    applicationName: 'web-app',
    repositoryUrl: 'https://github.com/org/web-app.git',
    requestedRef: 'abcdef1234',
    resolvedCommit: null,
    dockerfilePath: 'Dockerfile',
    buildContext: '.',
    targetRepository: 'localhost:5000/org/web-app',
    registryCredentialId: 'reg-1',
    registryCredentialName: 'Local Registry',
    status: 'queued',
    currentStage: 'queued',
    failedStage: null,
    imageDigest: null,
    imageReference: null,
    serviceId: null,
    errorMessage: null,
    logs: '',
    logTruncated: false,
    createdAt: 2000,
    startedAt: null,
    finishedAt: null,
  }
  const completed: GitBuild = {
    ...started,
    resolvedCommit: 'abcdef1234567890abcdef1234567890abcdef12',
    status: 'succeeded',
    currentStage: 'completed',
    imageDigest: 'sha256:2222222222222222222222222222222222222222222222222222222222222222',
    imageReference: 'localhost:5000/org/web-app@sha256:2222222222222222222222222222222222222222222222222222222222222222',
    serviceId: 'svc-1',
    logs: 'Checked out commit abcdef1234567890abcdef1234567890abcdef12.\nStep 1/2 : FROM alpine\nPushed image digest.\n',
    startedAt: 2001,
    finishedAt: 2050,
  }
  const history: GitBuildSummary[] = []

  fetchMock.mockImplementation((input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url === '/api/builder') {
      return Promise.resolve(Response.json({ configured: true, reachable: true, mode: 'dedicated-docker', engineVersion: '28.5.0', error: null }))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1' && (!init?.method || init.method === 'GET')) {
      return Promise.resolve(Response.json(history))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1' && init?.method === 'POST') {
      history.unshift(completed)
      return Promise.resolve(Response.json(started, { status: 202 }))
    }
    if (url === '/api/docker/git-builds/build-1/stream?swarmId=swarm-1') {
      return Promise.resolve(makeSseResponse([
        { event: 'snapshot', data: started },
        { event: 'log', data: { stage: 'clone', text: 'Cloning...' } },
        { event: 'done', data: completed },
      ]))
    }
    throw new Error(`Unexpected fetch: ${url}`)
  })

  const wrapper = mount(ApplicationGitBuild, {
    props: { swarmId: 'swarm-1', application: baseApp, registries: [registry] },
  })
  await flushPromises()

  expect(wrapper.text()).toContain('Dedicated builder ready')
  expect(wrapper.text()).toContain('Private (git-bot)')

  await wrapper.get('#git-build-ref').setValue('abcdef1234')
  await wrapper.get('form[aria-label="Build and deploy from Git"]').trigger('submit')
  await flushPromises()

  expect(wrapper.text()).toContain('abcdef123456')
  expect(wrapper.text()).toContain('sha256:222222222222')
  expect(wrapper.text()).toContain('Step 1/2 : FROM alpine')
  expect(wrapper.emitted('deployed')).toHaveLength(1)
})

it('reports failed stage and reassures operator that the running app remains in place', async () => {
  const failed: GitBuild = {
    id: 'build-fail',
    swarmId: 'swarm-1',
    applicationName: 'web-app',
    repositoryUrl: 'https://github.com/org/web-app.git',
    requestedRef: 'broken-branch',
    resolvedCommit: '9999999999999999999999999999999999999999',
    dockerfilePath: 'Dockerfile',
    buildContext: '.',
    targetRepository: 'localhost:5000/org/web-app',
    registryCredentialId: 'reg-1',
    registryCredentialName: 'Local Registry',
    status: 'failed',
    currentStage: 'build',
    failedStage: 'build',
    imageDigest: null,
    imageReference: null,
    serviceId: null,
    errorMessage: 'The command returned a non-zero code: 1',
    logs: 'Step 2/2 : RUN false\nERROR: The command returned a non-zero code: 1\n',
    logTruncated: false,
    createdAt: 3000,
    startedAt: 3001,
    finishedAt: 3020,
  }

  fetchMock.mockImplementation((input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url === '/api/builder') {
      return Promise.resolve(Response.json({ configured: true, reachable: true, mode: 'local-docker', engineVersion: '28.5.0', error: null }))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1' && (!init?.method || init.method === 'GET')) {
      return Promise.resolve(Response.json([]))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1' && init?.method === 'POST') {
      return Promise.resolve(Response.json({ ...failed, status: 'queued', failedStage: null, errorMessage: null }, { status: 202 }))
    }
    if (url === '/api/docker/git-builds/build-fail/stream?swarmId=swarm-1') {
      return Promise.resolve(makeSseResponse([
        { event: 'snapshot', data: failed },
        { event: 'done', data: failed },
      ]))
    }
    throw new Error(`Unexpected fetch: ${url}`)
  })

  const wrapper = mount(ApplicationGitBuild, {
    props: { swarmId: 'swarm-1', application: baseApp, registries: [registry] },
  })
  await flushPromises()

  await wrapper.get('#git-build-ref').setValue('broken-branch')
  await wrapper.get('form[aria-label="Build and deploy from Git"]').trigger('submit')
  await flushPromises()

  expect(wrapper.text()).toContain('Failed at build')
  expect(wrapper.text()).toContain('The running application was left in place')
  expect(wrapper.emitted('deployed')).toBeUndefined()
})

it('allows deploying a new application from a Git repository tab in ApplicationsPanel', async () => {
  const newBuild: GitBuild = {
    id: 'build-new',
    swarmId: 'swarm-1',
    applicationName: 'git-app',
    repositoryUrl: 'https://github.com/org/git-app.git',
    requestedRef: 'main',
    resolvedCommit: '1234567890abcdef1234567890abcdef12345678',
    dockerfilePath: 'Dockerfile',
    buildContext: '.',
    targetRepository: 'localhost:5000/org/git-app',
    registryCredentialId: 'reg-1',
    registryCredentialName: 'Local Registry',
    status: 'succeeded',
    currentStage: 'completed',
    failedStage: null,
    imageDigest: 'sha256:3333333333333333333333333333333333333333333333333333333333333333',
    imageReference: 'localhost:5000/org/git-app@sha256:3333333333333333333333333333333333333333333333333333333333333333',
    serviceId: 'svc-git',
    errorMessage: null,
    logs: 'Build complete\n',
    logTruncated: false,
    createdAt: 4000,
    startedAt: 4001,
    finishedAt: 4050,
  }
  const deployedApp: Application = {
    ...baseApp,
    id: 'svc-git',
    name: 'git-app',
    image: newBuild.imageReference,
    digest: newBuild.imageDigest,
    gitSource: null,
  }

  let deployed = false
  fetchMock.mockImplementation((input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url === '/api/registries') return Promise.resolve(Response.json([registry]))
    if (url === '/api/github/apps') return Promise.resolve(Response.json([]))
    if (url === '/api/builder') {
      return Promise.resolve(Response.json({ configured: true, reachable: true, mode: 'local-docker', engineVersion: '28.5.0', error: null }))
    }
    if (url === '/api/docker/services?swarmId=swarm-1') {
      return Promise.resolve(Response.json(deployed ? [deployedApp] : []))
    }
    if (url === '/api/docker/git-builds/deploy?swarmId=swarm-1' && init?.method === 'POST') {
      deployed = true
      return Promise.resolve(Response.json({ ...newBuild, status: 'queued', currentStage: 'queued' }, { status: 202 }))
    }
    if (url === '/api/docker/git-builds/build-new/stream?swarmId=swarm-1') {
      return Promise.resolve(makeSseResponse([
        { event: 'done', data: newBuild },
      ]))
    }
    if (url === '/api/docker/service/svc-git?swarmId=swarm-1') {
      return Promise.resolve(Response.json(deployedApp))
    }
    if (url.startsWith('/api/docker/service/svc-git/logs')) {
      return Promise.resolve(Response.json({ detail: 'No logs' }, { status: 501 }))
    }
    throw new Error(`Unexpected fetch: ${url}`)
  })

  const wrapper = mount(ApplicationsPanel, {
    props: { swarmId: 'swarm-1', cluster },
    global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
  })
  await flushPromises()

  const gitTab = wrapper.findAll('[role="tab"]').find(t => t.text().includes('Git repository'))
  expect(gitTab).toBeDefined()
  await gitTab!.trigger('click')
  await flushPromises()

  // GitHub App is now the default Git provider; switch to HTTPS URL for manual URL deploy test.
  const manualTab = wrapper.findAll('[role="tab"]').find(t => t.text().includes('HTTPS URL'))
  expect(manualTab).toBeDefined()
  await manualTab!.trigger('click')
  await flushPromises()

  await wrapper.get('#application-name').setValue('git-app')
  await wrapper.get('#application-git-url').setValue('https://github.com/org/git-app.git')
  await wrapper.get('#application-git-target').setValue('localhost:5000/org/git-app')
  const regSelect = wrapper.findAllComponents(Select).find(c => c.props('id') === 'application-registry')!
  regSelect.vm.$emit('update:modelValue', 'reg-1')
  regSelect.vm.$emit('change', 'reg-1')
  await flushPromises()

  await wrapper.get('form[aria-label="Deploy application"]').trigger('submit')
  await flushPromises()

  const deployCall = fetchMock.mock.calls.find(([url]) => url === '/api/docker/git-builds/deploy?swarmId=swarm-1')
  expect(deployCall).toBeDefined()
  expect(wrapper.text()).toContain('git-app')
  expect(wrapper.text()).toContain('sha256:333333333333')
})

it('preserves user-edited revision input across background application polling', async () => {
  fetchMock.mockImplementation((input) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url === '/api/builder') {
      return Promise.resolve(Response.json({ configured: true, reachable: true, mode: 'local-docker', engineVersion: '28.5.0', error: null }))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1') {
      return Promise.resolve(Response.json([]))
    }
    throw new Error(`Unexpected fetch: ${url}`)
  })

  const wrapper = mount(ApplicationGitBuild, {
    props: { swarmId: 'swarm-1', application: baseApp, registries: [registry] },
  })
  await flushPromises()

  const refInput = wrapper.get('#git-build-ref')
  await refInput.setValue('deadbeef1234')

  // Simulate background polling replacing the application/gitSource object with fresh references.
  await wrapper.setProps({
    application: {
      ...baseApp,
      gitSource: { ...baseApp.gitSource! },
    },
  })
  await flushPromises()

  expect((refInput.element as HTMLInputElement).value).toBe('deadbeef1234')
})

it('recovers cleanly when an SSE build stream closes prematurely before done', async () => {
  const running: GitBuild = {
    id: 'build-eof',
    swarmId: 'swarm-1',
    applicationName: 'web-app',
    repositoryUrl: 'https://github.com/org/web-app.git',
    requestedRef: 'main',
    resolvedCommit: '1234567890abcdef1234567890abcdef12345678',
    dockerfilePath: 'Dockerfile',
    buildContext: '.',
    targetRepository: 'localhost:5000/org/web-app',
    registryCredentialId: 'reg-1',
    registryCredentialName: 'Local Registry',
    status: 'running',
    currentStage: 'build',
    failedStage: null,
    imageDigest: null,
    imageReference: null,
    serviceId: null,
    errorMessage: null,
    logs: 'Step 1/2\n',
    logTruncated: false,
    createdAt: 5000,
    startedAt: 5001,
    finishedAt: null,
  }
  const done: GitBuild = {
    ...running,
    status: 'succeeded',
    currentStage: 'completed',
    imageDigest: 'sha256:4444444444444444444444444444444444444444444444444444444444444444',
    imageReference: 'localhost:5000/org/web-app@sha256:4444444444444444444444444444444444444444444444444444444444444444',
    serviceId: 'svc-1',
    logs: 'Step 1/2\nDone!\n',
    finishedAt: 5050,
  }

  fetchMock.mockImplementation((input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url === '/api/builder') {
      return Promise.resolve(Response.json({ configured: true, reachable: true, mode: 'local-docker', engineVersion: '28.5.0', error: null }))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1' && (!init?.method || init.method === 'GET')) {
      return Promise.resolve(Response.json([]))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1' && init?.method === 'POST') {
      return Promise.resolve(Response.json(running, { status: 202 }))
    }
    if (url === '/api/docker/git-builds/build-eof/stream?swarmId=swarm-1') {
      // Premature clean EOF without "done" event.
      return Promise.resolve(makeSseResponse([{ event: 'snapshot', data: running }]))
    }
    if (url === '/api/docker/git-builds/build-eof?swarmId=swarm-1') {
      return Promise.resolve(Response.json(done))
    }
    throw new Error(`Unexpected fetch: ${url}`)
  })

  const wrapper = mount(ApplicationGitBuild, {
    props: { swarmId: 'swarm-1', application: baseApp, registries: [registry] },
  })
  await flushPromises()

  await wrapper.get('form[aria-label="Build and deploy from Git"]').trigger('submit')
  await flushPromises()

  expect(wrapper.text()).toContain('succeeded')
  expect(wrapper.text()).toContain('sha256:444444444444')
  expect(wrapper.emitted('deployed')).toHaveLength(1)
})

it('links a GitHub App repository and enables auto-deploy on push to a selected branch', async () => {
  fetchMock.mockImplementation((input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url === '/api/builder') {
      return Promise.resolve(Response.json({ configured: true, reachable: true, mode: 'local-docker', engineVersion: '28.5.0', error: null }))
    }
    if (url === '/api/github/apps') {
      return Promise.resolve(Response.json([
        {
          id: 'gh-app-1',
          gitHubAppId: 123,
          name: 'unhost-prod',
          slug: 'unhost-prod',
          ownerLogin: 'acme',
          ownerType: 'Organization',
          htmlUrl: 'https://github.com/apps/unhost-prod',
          installUrl: 'https://github.com/apps/unhost-prod/installations/new',
          webhookUrl: 'https://unhost.example.com/api/webhooks/github/gh-app-1',
          publicBaseUrl: 'https://unhost.example.com',
          installations: [],
          linkedApplicationCount: 0,
          createdAt: 1000,
          updatedAt: 1000,
        },
      ]))
    }
    if (url === '/api/github/apps/gh-app-1/repositories') {
      return Promise.resolve(Response.json([
        {
          id: 900,
          installationId: 77,
          name: 'api',
          fullName: 'acme/api',
          private: true,
          htmlUrl: 'https://github.com/acme/api',
          cloneUrl: 'https://github.com/acme/api.git',
          defaultBranch: 'main',
          archived: false,
          disabled: false,
        },
      ]))
    }
    if (url === '/api/github/apps/gh-app-1/branches?installationId=77&repository=acme%2Fapi') {
      return Promise.resolve(Response.json([
        { name: 'main', commitSha: '1111111111111111111111111111111111111111', protected: true },
        { name: 'release', commitSha: '2222222222222222222222222222222222222222', protected: false },
      ]))
    }
    if (url.startsWith('/api/github/apps/gh-app-1/dockerfiles?')) {
      return Promise.resolve(Response.json({
        dockerfiles: [
          { path: 'Dockerfile', suggestedBuildContext: '.' },
          { path: 'services/api/Dockerfile', suggestedBuildContext: 'services/api' },
        ],
        truncated: false,
      }))
    }
    if (url === '/api/docker/service/svc-1/git-source?swarmId=swarm-1' && init?.method === 'PUT') {
      return Promise.resolve(Response.json({
        repositoryUrl: 'https://github.com/acme/api.git',
        defaultRef: 'main',
        dockerfilePath: 'Dockerfile',
        buildContext: 'services/api',
        targetRepository: 'localhost:5000/acme/api',
        registryCredentialId: null,
        hasGitCredentials: false,
        gitUsername: null,
        gitHubAppId: 'gh-app-1',
        gitHubInstallationId: 77,
        gitHubRepositoryId: 900,
        gitHubRepositoryFullName: 'acme/api',
        autoDeployEnabled: true,
        autoDeployBranch: 'release',
        createdAt: 1000,
        updatedAt: 2000,
      }))
    }
    if (url === '/api/docker/service/svc-1/builds?swarmId=swarm-1') {
      return Promise.resolve(Response.json([]))
    }
    throw new Error(`Unexpected fetch: ${url}`)
  })

  const wrapper = mount(ApplicationGitBuild, {
    props: { swarmId: 'swarm-1', application: { ...baseApp, gitSource: null }, registries: [registry] },
    global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
  })
  await flushPromises()

  await wrapper.findAll('button').find(b => b.text().includes('Configure Git source'))!.trigger('click')
  await flushPromises()

  const githubTab = wrapper.findAll('[role="tab"]').find(t => t.text().includes('GitHub App'))!
  await githubTab.trigger('click')
  await flushPromises()

  expect(wrapper.text()).toContain('Connected GitHub account')

  const repoSelect = wrapper.findAllComponents(Select).find(c => c.props('id') === 'git-source-github-repo')!
  repoSelect.vm.$emit('update:modelValue', '77:900')
  repoSelect.vm.$emit('change', '77:900')
  await flushPromises()

  // Selecting a discovered nested Dockerfile auto-fills both Dockerfile path and build context!
  const dockerfileSelect = wrapper.findAllComponents(Select).find(c => c.props('id') === 'git-source-dockerfile-select')!
  dockerfileSelect.vm.$emit('change', 'services/api/Dockerfile')
  await flushPromises()
  expect((wrapper.get('#git-source-context').element as HTMLInputElement).value).toBe('services/api')

  await wrapper.get('#git-source-target').setValue('localhost:5000/acme/api')
  await wrapper.get('input[type="checkbox"]').setValue(true)
  await flushPromises()
  const branchSelect = wrapper.findAllComponents(Select).find(c => c.props('id') === 'git-source-autodeploy-branch')!
  branchSelect.vm.$emit('update:modelValue', 'release')
  branchSelect.vm.$emit('change', 'release')
  await flushPromises()

  await wrapper.get('form[aria-label="Configure Git source"]').trigger('submit')
  await flushPromises()

  const saveCall = fetchMock.mock.calls.find(
    ([url, init]) => url === '/api/docker/service/svc-1/git-source?swarmId=swarm-1' && init?.method === 'PUT',
  )
  expect(saveCall).toBeDefined()
  const body = JSON.parse(String(saveCall![1]!.body)) as Record<string, unknown>
  expect(body.gitHubAppId).toBe('gh-app-1')
  expect(body.gitHubInstallationId).toBe(77)
  expect(body.gitHubRepositoryId).toBe(900)
  expect(body.dockerfilePath).toBe('Dockerfile')
  expect(body.buildContext).toBe('services/api')
  expect(body.autoDeployEnabled).toBe(true)
  expect(body.autoDeployBranch).toBe('release')
  expect(wrapper.text()).toContain('Auto-deploy: release')
})

it('allows deploying from Git without specifying a target repository (defaults to UnHost internal registry)', async () => {
  let postedBody: Record<string, unknown> | null = null
  const createdBuild: GitBuild = {
    id: 'build-internal-1',
    swarmId: 'swarm-1',
    applicationName: 'zero-config-app',
    repositoryUrl: 'https://github.com/org/zero-config.git',
    requestedRef: 'main',
    resolvedCommit: '1234567890abcdef1234567890abcdef12345678',
    dockerfilePath: 'Dockerfile',
    buildContext: '.',
    targetRepository: '127.0.0.1:5050/unhost/swarm-1/zero-config-app',
    registryCredentialId: null,
    registryCredentialName: 'UnHost Internal Registry',
    status: 'succeeded',
    currentStage: 'completed',
    failedStage: null,
    imageDigest: 'sha256:4444444444444444444444444444444444444444444444444444444444444444',
    imageReference: '127.0.0.1:5050/unhost/swarm-1/zero-config-app@sha256:4444444444444444444444444444444444444444444444444444444444444444',
    serviceId: 'svc-int-1',
    errorMessage: null,
    logs: 'Pushed to internal registry.\n',
    logTruncated: false,
    createdAt: 3000,
    startedAt: 3001,
    finishedAt: 3010,
  }

  fetchMock.mockImplementation((input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url.includes('/api/docker/services')) return Promise.resolve(Response.json([]))
    if (url.includes('/api/docker/volumes')) return Promise.resolve(Response.json([]))
    if (url.includes('/api/registries')) return Promise.resolve(Response.json([]))
    if (url.includes('/api/builder')) return Promise.resolve(Response.json({ configured: true, reachable: true, mode: 'local-docker' }))
    if (url.includes('/api/github/apps')) return Promise.resolve(Response.json([]))
    if (url.includes('/api/docker/git-builds/deploy') && init?.method === 'POST') {
      postedBody = JSON.parse(String(init.body)) as Record<string, unknown>
      return Promise.resolve(Response.json(createdBuild, { status: 202 }))
    }
    if (url.includes('/api/docker/git-builds/build-internal-1/stream')) {
      return Promise.resolve(makeSseResponse([{ event: 'done', data: createdBuild }]))
    }
    if (url.includes('/api/docker/service/svc-int-1')) {
      return Promise.resolve(Response.json({
        ...baseApp,
        id: 'svc-int-1',
        name: 'zero-config-app',
        registryCredentialId: null,
        gitSource: {
          repositoryUrl: 'https://github.com/org/zero-config.git',
          defaultRef: 'main',
          dockerfilePath: 'Dockerfile',
          buildContext: '.',
          targetRepository: '',
          useInternalRegistry: true,
          effectiveTargetRepository: '127.0.0.1:5050/unhost/swarm-1/zero-config-app',
          registryCredentialId: null,
          hasGitCredentials: false,
          gitUsername: null,
          createdAt: 3000,
          updatedAt: 3000,
        },
      }))
    }
    return Promise.resolve(Response.json([]))
  })

  const wrapper = mount(ApplicationsPanel, {
    props: { swarmId: 'swarm-1', cluster },
    global: { stubs: { RouterLink: true, ApplicationLogs: true, PublicRoutes: true, ApplicationSettings: true, ApplicationStorage: true, ApplicationDeployments: true, ServiceTasks: true } },
  })
  await flushPromises()

  await wrapper.findAll('button').find(b => b.text().includes('Deploy application'))!.trigger('click')
  await flushPromises()
  await wrapper.findAll('button').find(b => b.text().includes('Git repository'))!.trigger('click')
  await flushPromises()
  await wrapper.findAll('button').find(b => b.text().includes('HTTPS URL'))!.trigger('click')
  await flushPromises()

  await wrapper.get('#application-name').setValue('zero-config-app')
  await wrapper.get('#application-git-url').setValue('https://github.com/org/zero-config.git')
  await wrapper.get('form[aria-label="Deploy application"]').trigger('submit')
  await flushPromises()

  expect(postedBody).not.toBeNull()
  expect(postedBody!.targetRepository).toBeNull()
  expect(postedBody!.registryCredentialId).toBeUndefined()
})
