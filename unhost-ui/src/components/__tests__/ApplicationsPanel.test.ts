import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ApplicationsPanel from '../ApplicationsPanel.vue'
import type { Application } from '@/lib/applications'
import type { LocalCluster } from '@/lib/cluster'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()
const cluster: LocalCluster = {
  state: 'manager', imported: true, swarmId: 'swarm', engineVersion: '28.5.0', nodes: [],
}
const app: Application = {
  id: 'app', name: 'example', managed: true, kind: 'worker',
  image: 'nginx:stable@sha256:abc', digest: 'sha256:abc', desiredReplicas: 1, runningReplicas: 0,
  rolloutStatus: 'degraded', rolloutMessage: 'Waiting for tasks',
  taskErrors: [{ taskId: 'task', state: 'rejected', message: 'Pull failed', error: 'Image unavailable' }],
}
const external: Application = { ...app, id: 'external', name: 'proxy', managed: false, kind: null }
const noContent = () => new Response(null, { status: 204 })

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

function mountPanel() {
  return mount(ApplicationsPanel, { props: { swarmId: 'swarm', cluster } })
}

it('reports deployment errors, then refreshes and inspects the successfully deployed application', async () => {
  fetchMock.mockResolvedValueOnce(Response.json([]))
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

  fetchMock.mockResolvedValueOnce(Response.json({ detail: 'Choose another application name.' }, { status: 409 }))
  await form.trigger('submit')
  await flushPromises()
  expect(form.get('[role="alert"]').text()).toBe('Choose another application name.')

  fetchMock.mockResolvedValueOnce(Response.json({ id: 'app', warnings: null }))
    .mockResolvedValueOnce(Response.json([app, external])).mockResolvedValueOnce(Response.json(app))
    .mockResolvedValueOnce(Response.json({ detail: 'The configured driver cannot read logs.' }, { status: 501 }))
  await form.trigger('submit')
  await flushPromises()

  expect(fetchMock).toHaveBeenNthCalledWith(3, '/api/docker/service?swarmId=swarm', expect.objectContaining({
    method: 'POST',
    body: JSON.stringify({ name: 'example', kind: 'worker', image: 'nginx:stable', mode: { replicated: { replicas: 1 } } }),
  }))
  expect(fetchMock.mock.calls.slice(3, 5).map(([path]) => path)).toEqual([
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
  fetchMock.mockResolvedValueOnce(Response.json([app])).mockResolvedValueOnce(Response.json(app))
    .mockResolvedValueOnce(Response.json({}, { status: 501 }))
  const wrapper = mountPanel()
  await flushPromises()
  expect(wrapper.get('li button').attributes('aria-pressed')).toBe('true')
  const button = (label: string) => {
    const match = wrapper.findAll('button').find(item => item.text() === label)
    if (!match) throw new Error('Missing button ' + label)
    return match
  }

  const scaled = { ...app, desiredReplicas: 0 }
  fetchMock.mockResolvedValueOnce(noContent()).mockResolvedValueOnce(Response.json([scaled]))
    .mockResolvedValueOnce(Response.json(scaled))
  await wrapper.get('#desired-replicas').setValue('0')
  await wrapper.get('form[aria-label="Scale application"]').trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/docker/service/app/scale?swarmId=swarm',
    expect.objectContaining({ method: 'POST', body: '{"replicas":0}' }))

  fetchMock.mockResolvedValueOnce(Response.json({ detail: 'Restart is pending.' }, { status: 409 }))
  await button('Restart').trigger('click')
  await flushPromises()
  expect(wrapper.get('[aria-label="Application actions"] [role="alert"]').text()).toBe('Restart is pending.')
  for (const label of ['Retry restart', 'Restart']) {
    fetchMock.mockResolvedValueOnce(noContent()).mockResolvedValueOnce(Response.json([scaled]))
      .mockResolvedValueOnce(Response.json(scaled))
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
  fetchMock.mockResolvedValueOnce(noContent()).mockResolvedValueOnce(Response.json([]))
  await button('Confirm removal').trigger('click')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/docker/service/app?swarmId=swarm',
    expect.objectContaining({ method: 'DELETE' }))
  expect(wrapper.find('article').exists()).toBe(false)
  expect(wrapper.text()).toContain('No applications or external services')
})

it('inspects external services read-only and aborts log requests on reconnect and selection change', async () => {
  const encoder = new TextEncoder()
  let stream: ReadableStreamDefaultController<Uint8Array> | undefined
  const logs = new Response(new ReadableStream<Uint8Array>({
    start(controller) { stream = controller },
  }), { headers: { 'Content-Type': 'text/event-stream' } })
  fetchMock.mockResolvedValueOnce(Response.json([external, app])).mockResolvedValueOnce(Response.json(external))
    .mockResolvedValueOnce(logs)
  const wrapper = mountPanel()
  await flushPromises()
  expect(wrapper.get('li button').attributes('aria-pressed')).toBe('true')
  const reconnect = wrapper.get('form[aria-label="Reconnect logs"] button')
  expect(reconnect.text()).toBe('Connecting…')
  expect(reconnect.attributes('disabled')).toBeDefined()
  expect(wrapper.get('article').text()).toContain('External service · Read-only')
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

  const firstSignal = fetchMock.mock.calls[2]?.[1]?.signal
  fetchMock.mockImplementationOnce(() => new Promise(() => undefined))
  await wrapper.get('#log-tail').setValue('25')
  await wrapper.get('form[aria-label="Reconnect logs"]').trigger('submit')
  expect(firstSignal?.aborted).toBe(true)
  expect(fetchMock).toHaveBeenLastCalledWith('/api/docker/service/external/logs?swarmId=swarm&tail=25',
    expect.anything())
  const secondSignal = fetchMock.mock.calls[3]?.[1]?.signal
  fetchMock.mockResolvedValueOnce(Response.json(app)).mockResolvedValueOnce(Response.json({}, { status: 501 }))
  const appButton = wrapper.findAll('li button').find(item => item.text().includes('example'))
  if (!appButton) throw new Error('Missing application')
  await appButton.trigger('click')
  await flushPromises()
  expect(secondSignal?.aborted).toBe(true)
  stream?.close()
})

it('lets the operator dismiss a missing application and select another service', async () => {
  fetchMock.mockResolvedValueOnce(Response.json([app, external]))
    .mockResolvedValueOnce(Response.json({ detail: 'Application was removed.' }, { status: 404 }))
    .mockResolvedValueOnce(Response.json(external))
    .mockResolvedValueOnce(Response.json({}, { status: 501 }))
  const wrapper = mountPanel()
  await flushPromises()
  expect(wrapper.get('[role="alert"]').text()).toBe('Application was removed.')
  const dismiss = wrapper.findAll('button').find(button => button.text() === 'Dismiss')
  if (!dismiss) throw new Error('Missing dismiss button')
  await dismiss.trigger('click')
  expect(wrapper.text()).toContain('Select an application or service to view its details.')
  const externalButton = wrapper.findAll('li button').find(button => button.text().includes('proxy'))
  if (!externalButton) throw new Error('Missing external service')
  await externalButton.trigger('click')
  await flushPromises()
  expect(wrapper.get('article').text()).toContain('proxy')
})
