import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ApplicationsPanel from '../ApplicationsPanel.vue'
import { Select } from '@/components/ui/select'
import type { Application } from '@/lib/applications'
import type { LocalCluster } from '@/lib/cluster'
import type { RegistryCredential } from '@/lib/registries'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()
const cluster: LocalCluster = {
  state: 'manager', imported: true, swarmId: 'swarm', engineVersion: '28.5.0', nodes: [],
}
const app: Application = {
  id: 'app', name: 'example', managed: true, kind: 'worker', version: 1,
  image: 'nginx:stable@sha256:abc', digest: 'sha256:abc', desiredReplicas: 1, runningReplicas: 0,
  rolloutStatus: 'degraded', rolloutMessage: 'Waiting for tasks',
  taskErrors: [{ taskId: 'task', state: 'rejected', message: 'Pull failed', error: 'Image unavailable' }],
  registryCredentialId: null,
}
const external: Application = {
  ...app,
  id: 'external',
  name: 'proxy',
  managed: false,
  kind: null,
  version: 7,
  serviceMode: 'replicated',
  // Older servers may still advertise write access.
  canScale: true,
  canRestart: true,
  stackName: 'edge',
  logDriver: 'json-file',
  tasks: [
    {
      taskId: 'task-ext-1234567890',
      slot: 1,
      nodeId: 'node-1',
      nodeHostname: 'manager-1',
      desiredState: 'running',
      state: 'running',
      message: 'started',
      error: null,
      image: 'nginx:stable@sha256:abc',
      createdAt: '2026-12-27T01:00:00Z',
      updatedAt: '2026-12-27T01:01:00Z',
    },
  ],
}
const noContent = () => new Response(null, { status: 204 })

let mockRegistries: RegistryCredential[] = []
let responseQueue: Array<() => Promise<Response>> = []

function enqueueResponse(response: Response | (() => Promise<Response>)) {
  responseQueue.push(typeof response === 'function' ? response : () => Promise.resolve(response))
}

beforeEach(() => {
  mockRegistries = []
  responseQueue = []
  fetchMock.mockReset()
  fetchMock.mockImplementation((input, init) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    if (url === '/api/registries' && (!init?.method || init.method === 'GET')) {
      return Promise.resolve(Response.json(mockRegistries))
    }
    if (url.includes('/deployments?') && (!init?.method || init.method === 'GET')) {
      return Promise.resolve(Response.json({
        latestDeployment: null,
        lastWorkingDeployment: null,
        deployments: [],
      }))
    }
    if (url.includes('/docker/volumes?') && (!init?.method || init.method === 'GET')) {
      return Promise.resolve(Response.json([]))
    }
    const next = responseQueue.shift()
    if (!next) throw new Error(`Unexpected fetch to ${url}`)
    return next()
  })
  vi.stubGlobal('fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

function mountPanel() {
  return mount(ApplicationsPanel, {
    props: { swarmId: 'swarm', cluster },
    global: { stubs: { RouterLink: { template: '<a><slot /></a>' } } },
  })
}

it('reports deployment errors, then refreshes and inspects the successfully deployed application', async () => {
  enqueueResponse(Response.json([]))
  const wrapper = mountPanel()
  await flushPromises()
  const toggle = wrapper.get('[aria-controls="deploy-application"]')
  const form = wrapper.get('form[aria-label="Deploy application"]')
  expect(toggle.attributes('aria-expanded')).toBe('true')
  expect(form.isVisible()).toBe(true)
  await toggle.trigger('click')
  expect(toggle.attributes('aria-expanded')).toBe('false')
  expect(wrapper.get('#deploy-application').attributes('style')).toContain('display: none')
  await toggle.trigger('click')
  await form.get('#application-name').setValue('example')
  await form.get('#application-image').setValue('nginx:stable')
  const worker = form.get('button[aria-pressed="false"]')
  expect(worker.text()).toBe('worker')
  await worker.trigger('click')
  expect(worker.attributes('aria-pressed')).toBe('true')

  enqueueResponse(Response.json({ detail: 'Choose another application name.' }, { status: 409 }))
  await form.trigger('submit')
  await flushPromises()
  expect(form.get('[role="alert"]').text()).toBe('Choose another application name.')

  enqueueResponse(Response.json({ id: 'app', warnings: null }))
  enqueueResponse(Response.json([app, external]))
  enqueueResponse(Response.json(app))
  enqueueResponse(Response.json({ detail: 'The configured driver cannot read logs.' }, { status: 501 }))
  await form.trigger('submit')
  await flushPromises()

  const deployCalls = fetchMock.mock.calls.filter(([path]) => path === '/api/docker/service?swarmId=swarm')
  expect(deployCalls[1]?.[1]).toEqual(expect.objectContaining({
    method: 'POST',
    body: JSON.stringify({ name: 'example', kind: 'worker', image: 'nginx:stable', mode: { replicated: { replicas: 1 } } }),
  }))
  const nonRegistryPaths = fetchMock.mock.calls
    .map(([path]) => path)
    .filter(path => path !== '/api/registries' && !String(path).includes('/docker/volumes?'))
  expect(nonRegistryPaths.slice(3, 5)).toEqual([
    '/api/docker/services?swarmId=swarm', '/api/docker/service/app?swarmId=swarm',
  ])
  const details = wrapper.get('article')
  expect(details.text()).toContain('Worker application')
  expect(details.text()).toContain('0 / 1')
  expect(details.text()).toContain('sha256:abc')
  expect(details.text()).toContain('Waiting for tasks')
  expect(details.text()).toContain('rejected')
  expect(details.text()).toContain('Pull failed')
  expect(details.text()).toContain('Image unavailable')
  const writeText = vi.fn().mockResolvedValue(undefined)
  vi.stubGlobal('navigator', { clipboard: { writeText } })
  vi.useFakeTimers()
  try {
    const copy = details.get('[aria-label="Copy digest"]')
    await copy.trigger('click')
    await flushPromises()
    expect(writeText).toHaveBeenCalledWith('sha256:abc')
    expect(copy.find('.lucide-check').exists()).toBe(true)
    expect(details.text()).toContain('Digest copied.')
    await vi.advanceTimersByTimeAsync(2000)
    expect(copy.find('.lucide-copy').exists()).toBe(true)
    expect(details.text()).not.toContain('Digest copied.')
  } finally {
    vi.useRealTimers()
  }
  expect(details.text()).toContain('Live logs unavailable')
  expect(details.get('[role="alert"]').text()).toBe('The configured driver cannot read logs.')
})

it('scales, retries restart with the same key, and removes only after confirmation', async () => {
  enqueueResponse(Response.json([app]))
  enqueueResponse(Response.json(app))
  enqueueResponse(Response.json({}, { status: 501 }))
  const wrapper = mountPanel()
  await flushPromises()
  expect(wrapper.get('li button').attributes('aria-pressed')).toBe('true')
  const button = (label: string) => {
    const match = wrapper.findAll('button').find(item => item.text() === label)
    if (!match) throw new Error('Missing button ' + label)
    return match
  }

  const scaled = { ...app, desiredReplicas: 0 }
  enqueueResponse(noContent())
  enqueueResponse(Response.json([scaled]))
  enqueueResponse(Response.json(scaled))
  await wrapper.get('#desired-replicas').setValue('0')
  await wrapper.get('form[aria-label="Scale application"]').trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/docker/service/app/scale?swarmId=swarm',
    expect.objectContaining({ method: 'POST', body: '{"replicas":0}' }))

  enqueueResponse(Response.json({ detail: 'Restart is pending.' }, { status: 409 }))
  await button('Restart').trigger('click')
  await flushPromises()
  expect(wrapper.get('[aria-label="Application actions"] [role="alert"]').text()).toBe('Restart is pending.')
  for (const label of ['Retry restart', 'Restart']) {
    enqueueResponse(noContent())
    enqueueResponse(Response.json([scaled]))
    enqueueResponse(Response.json(scaled))
    await button(label).trigger('click')
    await flushPromises()
  }
  const keys = fetchMock.mock.calls.filter(([path]) => String(path).includes('/restart?'))
    .map(([, init]) => new Headers(init?.headers).get('Idempotency-Key'))
  expect(keys[0]).toMatch(/^[a-f0-9]{32}$/)
  expect(keys[1]).toBe(keys[0])
  expect(keys[2]).not.toBe(keys[0])

  const callsBeforeRemove = fetchMock.mock.calls.length
  await button('Remove').trigger('click')
  expect(wrapper.text()).toContain('Remove example from this Swarm cluster?')
  expect(fetchMock).toHaveBeenCalledTimes(callsBeforeRemove)
  await button('Cancel').trigger('click')
  expect(wrapper.text()).not.toContain('Confirm removal')
  await button('Remove').trigger('click')
  enqueueResponse(noContent())
  enqueueResponse(Response.json([]))
  await button('Confirm removal').trigger('click')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/docker/service/app?swarmId=swarm',
    expect.objectContaining({ method: 'DELETE' }))
  expect(wrapper.find('article').exists()).toBe(false)
  expect(wrapper.text()).toContain('No applications or external services')
})

it('separates external services from UnHost apps, renders tasks and logs, and aborts log requests on reconnect and selection change', async () => {
  const encoder = new TextEncoder()
  let stream: ReadableStreamDefaultController<Uint8Array> | undefined
  const logs = new Response(new ReadableStream<Uint8Array>({
    start(controller) { stream = controller },
  }), { headers: { 'Content-Type': 'text/event-stream' } })
  enqueueResponse(Response.json([external, app]))
  enqueueResponse(Response.json(external))
  enqueueResponse(logs)
  const wrapper = mountPanel()
  await flushPromises()
  expect(wrapper.find('[aria-label="UnHost applications"]').text()).toContain('example')
  expect(wrapper.find('[aria-label="External Swarm services"]').text()).toContain('proxy')
  expect(wrapper.get('[aria-label="External Swarm services"] li button').attributes('aria-pressed')).toBe('true')
  const reconnect = wrapper.get('form[aria-label="Reconnect logs"] button')
  expect(reconnect.text()).toBe('Connecting…')
  expect(reconnect.attributes('disabled')).toBeDefined()
  const article = wrapper.get('article')
  expect(article.text()).toContain('External Swarm service')
  expect(article.text()).toContain('Managed outside UnHost')
  expect(article.text()).toContain('Stack edge')
  expect(article.text()).toContain('Read-only')
  expect(article.text()).toContain('manager-1')
  expect(article.text()).toContain('task-ext-123')
  expect(wrapper.find('[aria-label="Application actions"]').exists()).toBe(false)
  stream?.enqueue(encoder.encode('event: ready\ndata: null\n\n'))
  await flushPromises()
  expect(wrapper.text()).toContain('No log entries received.')
  stream?.enqueue(encoder.encode(
    'event: log\ndata: {"stream":"stdout","text":"booted\\n"}\n\n' +
    'event: log\ndata: {"stream":"stderr","text":"warning\\n"}\n\n',
  ))
  await flushPromises()
  expect(wrapper.get('[title="stdout"]').text()).toBe('booted')
  expect(wrapper.get('[title="stderr"]').text()).toBe('warning')

  const output = wrapper.get('[aria-label="Application log output"]')
  Object.defineProperties(output.element, {
    scrollHeight: { value: 400 }, clientHeight: { value: 100 },
  })
  stream?.enqueue(encoder.encode('event: log\ndata: {"stream":"stdout","text":"next"}\n\n'))
  await flushPromises()
  expect(output.element.scrollTop).toBeGreaterThanOrEqual(300)
  output.element.scrollTop = 50
  await output.trigger('scroll')
  stream?.enqueue(encoder.encode('event: log\ndata: {"stream":"stdout","text":"later"}\n\n'))
  await flushPromises()
  expect(output.element.scrollTop).toBe(50)

  const logCalls = () => fetchMock.mock.calls.filter(([path]) => String(path).includes('/logs?'))
  const firstSignal = logCalls()[0]?.[1]?.signal
  enqueueResponse(() => new Promise(() => undefined))
  await wrapper.get('#log-tail').setValue('25')
  await wrapper.get('form[aria-label="Reconnect logs"]').trigger('submit')
  expect(firstSignal?.aborted).toBe(true)
  expect(fetchMock).toHaveBeenLastCalledWith('/api/docker/service/external/logs?swarmId=swarm&tail=25',
    expect.anything())
  const secondSignal = logCalls()[1]?.[1]?.signal
  enqueueResponse(Response.json(app))
  enqueueResponse(Response.json({}, { status: 501 }))
  const appButton = wrapper.findAll('li button').find(item => item.text().includes('example'))
  if (!appButton) throw new Error('Missing application')
  await appButton.trigger('click')
  await flushPromises()
  expect(secondSignal?.aborted).toBe(true)
  stream?.close()
})

it.each(['replicated', 'global', 'replicated-job', 'global-job'] as const)(
  'keeps %s services read-only even when the server advertises write access',
  async serviceMode => {
    const service = { ...external, serviceMode, completedTasks: 3, desiredReplicas: 3 }
    enqueueResponse(Response.json([service]))
    enqueueResponse(Response.json(service))
    enqueueResponse(Response.json({}, { status: 501 }))
    const wrapper = mountPanel()
    await flushPromises()

    const article = wrapper.get('article')
    expect(article.text()).toContain('Read-only')
    if (serviceMode.endsWith('-job')) expect(article.text()).toContain('3 / 3 completed')
    expect(article.find('[aria-label="Application actions"]').exists()).toBe(false)
    expect(article.find('form[aria-label="Scale external service"]').exists()).toBe(false)
    for (const button of article.findAll('button')) {
      expect(button.text()).not.toMatch(/scale|restart|update image|remove/i)
    }
  },
)

it('lets the operator dismiss a missing application and select another service', async () => {
  enqueueResponse(Response.json([app, external]))
  enqueueResponse(Response.json({ detail: 'Application was removed.' }, { status: 404 }))
  enqueueResponse(Response.json(external))
  enqueueResponse(Response.json({}, { status: 501 }))
  const wrapper = mountPanel()
  await flushPromises()
  expect(wrapper.get('[role="alert"]').text()).toBe('Application was removed.')
  const dismiss = wrapper.findAll('button').find(button => button.text() === 'Dismiss')
  if (!dismiss) throw new Error('Missing dismiss button')
  await dismiss.trigger('click')
  expect(wrapper.text()).toContain('Select an application or service to view its details.')
  const externalButton = wrapper.findAll('li button').find(item => item.text().includes('proxy'))
  if (!externalButton) throw new Error('Missing external service')
  await externalButton.trigger('click')
  await flushPromises()
  expect(wrapper.get('article').text()).toContain('proxy')
})

it('deploys with a saved registry credential and preserves the existing deployment when an image update fails', async () => {
  mockRegistries = [
    { id: 'reg-1', name: 'GHCR', serverAddress: 'ghcr.io', username: 'bot', createdAt: 1, updatedAt: 1 },
  ]
  const privateApp: Application = {
    ...app,
    id: 'priv-1',
    name: 'private-web',
    kind: 'web',
    image: 'ghcr.io/org/app@sha256:1111',
    digest: 'sha256:1111',
    registryCredentialId: 'reg-1',
  }
  enqueueResponse(Response.json([]))
  const wrapper = mountPanel()
  await flushPromises()

  const deployForm = wrapper.get('form[aria-label="Deploy application"]')
  await deployForm.get('#application-name').setValue('private-web')
  await deployForm.get('#application-image').setValue('ghcr.io/org/app:1.0')
  const registrySelect = wrapper.findAllComponents(Select).find(c => c.props('id') === 'application-registry')!
  registrySelect.vm.$emit('update:modelValue', 'reg-1')
  registrySelect.vm.$emit('change', 'reg-1')
  await flushPromises()

  enqueueResponse(Response.json({ id: 'priv-1', warnings: null }))
  enqueueResponse(Response.json([privateApp]))
  enqueueResponse(Response.json(privateApp))
  enqueueResponse(Response.json({}, { status: 501 }))
  await deployForm.trigger('submit')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith('/api/docker/service?swarmId=swarm', expect.objectContaining({
    method: 'POST',
    body: JSON.stringify({
      name: 'private-web',
      kind: 'web',
      image: 'ghcr.io/org/app:1.0',
      mode: { replicated: { replicas: 1 } },
      registryCredentialId: 'reg-1',
    }),
  }))

  await wrapper.findAll('button').find(b => b.text() === 'Update image')!.trigger('click')
  const updateForm = wrapper.get('form[aria-label="Update application image"]')
  await updateForm.get('#update-image').setValue('ghcr.io/org/app:2.0')
  enqueueResponse(Response.json({ detail: 'Registry authentication failed using saved credential GHCR.' }, { status: 422 }))
  await updateForm.trigger('submit')
  await flushPromises()

  expect(updateForm.get('[role="alert"]').text()).toContain('Registry authentication failed')
  expect(wrapper.get('article').text()).toContain('sha256:1111')
})
