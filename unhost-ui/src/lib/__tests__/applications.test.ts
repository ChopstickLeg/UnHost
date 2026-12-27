import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import {
  createApplicationSecret,
  deployApplication,
  followApplicationLogs,
  inspectApplication,
  listApplications,
  removeApplicationSecret,
  restartApplication,
  rotateApplicationSecret,
  scaleApplication,
  updateApplicationEnvironment,
} from '../applications'
import type { LogEvent } from '../applications'

const fetchMock = vi.fn<typeof fetch>()

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

it('encodes Swarm and application identifiers and rejects malformed application responses', async () => {
  fetchMock.mockResolvedValueOnce(Response.json([{ id: 'missing-fields' }]))
  await expect(listApplications('swarm &1')).rejects.toThrow('unexpected applications response')
  expect(fetchMock).toHaveBeenLastCalledWith('/api/docker/services?swarmId=swarm+%261',
    expect.objectContaining({ credentials: 'same-origin' }))

  fetchMock.mockResolvedValueOnce(Response.json({ detail: 'Refresh the cluster selection.' }, { status: 409 }))
  await expect(inspectApplication('swarm &1', 'service/1')).rejects.toMatchObject({
    status: 409, message: 'Refresh the cluster selection.',
  })
  expect(fetchMock).toHaveBeenLastCalledWith('/api/docker/service/service%2F1?swarmId=swarm+%261',
    expect.anything())
})

it('sends initial environment variables and write-only secrets on deploy and calls settings endpoints', async () => {
  fetchMock.mockResolvedValueOnce(Response.json({ id: 'svc-1', warnings: null }))
  const id = await deployApplication('swarm-1', {
    name: 'billing',
    kind: 'web',
    image: 'ghcr.io/team/billing:1',
    replicas: 1,
    environmentVariables: [{ name: 'LOG_LEVEL', value: 'info' }],
    secrets: [{ name: 'db_password', value: 's3cr3t', target: 'db.pass' }],
  })
  expect(id).toBe('svc-1')
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service?swarmId=swarm-1',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({
        name: 'billing',
        kind: 'web',
        image: 'ghcr.io/team/billing:1',
        mode: { replicated: { replicas: 1 } },
        environmentVariables: [{ name: 'LOG_LEVEL', value: 'info' }],
        secrets: [{ name: 'db_password', value: 's3cr3t', target: 'db.pass' }],
      }),
    }),
  )

  fetchMock.mockResolvedValueOnce(Response.json({ warnings: null }))
  await updateApplicationEnvironment({ agent: 'cluster-1', swarm: 'swarm-r' }, 'svc-1', 4, [
    { name: 'LOG_LEVEL', value: 'debug' },
  ])
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/agents/cluster-1/docker/service/svc-1/env?swarmId=swarm-r&version=4',
    expect.objectContaining({
      method: 'PUT',
      body: JSON.stringify({ variables: [{ name: 'LOG_LEVEL', value: 'debug' }] }),
    }),
  )

  const secretMeta = {
    name: 'db_password',
    target: 'db_password',
    mountPath: '/run/secrets/db_password',
    version: 1,
    updatedAt: 1700000000000,
    secretId: 'sec-1',
    activeOnRunningTasks: false,
    activeVersion: null,
  }
  fetchMock.mockResolvedValueOnce(Response.json({ secret: secretMeta, warnings: null }, { status: 201 }))
  const created = await createApplicationSecret('swarm-1', 'svc-1', 5, { name: 'db_password', value: 'top-secret' })
  expect(created.mountPath).toBe('/run/secrets/db_password')
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/secrets?swarmId=swarm-1&version=5',
    expect.objectContaining({ method: 'POST', body: JSON.stringify({ name: 'db_password', value: 'top-secret' }) }),
  )

  fetchMock.mockResolvedValueOnce(Response.json({ secret: { ...secretMeta, version: 2 }, warnings: null }))
  const rotated = await rotateApplicationSecret('swarm-1', 'svc-1', 6, 'db_password', 'new-secret')
  expect(rotated.version).toBe(2)
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/secrets/db_password/rotate?swarmId=swarm-1&version=6',
    expect.objectContaining({ method: 'POST', body: JSON.stringify({ value: 'new-secret' }) }),
  )

  fetchMock.mockResolvedValueOnce(Response.json({ warnings: null }))
  await removeApplicationSecret('swarm-1', 'svc-1', 7, 'db_password')
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/secrets/db_password?swarmId=swarm-1&version=7',
    expect.objectContaining({ method: 'DELETE' }),
  )
})

it('parses ready and log events across CRLF and UTF-8 chunk boundaries', async () => {
  const data = new TextEncoder().encode(
    ': comment\r\nevent: ready\r\ndata: null\r\n\r\n' +
    'event: log\r\ndata: {"stream":"stderr",\r\ndata: "text":"café\\n"}\r\n\r\n',
  )
  fetchMock.mockResolvedValueOnce(new Response(new ReadableStream({
    start(controller) {
      for (const byte of data) controller.enqueue(Uint8Array.of(byte))
      controller.close()
    },
  }), { headers: { 'Content-Type': 'text/event-stream' } }))
  const { signal } = new AbortController()
  const events: LogEvent[] = []
  await followApplicationLogs({ swarmId: 'cluster', id: 'app', tail: 0, signal }, event => events.push(event))

  expect(events).toEqual([{ kind: 'ready' }, { kind: 'log', stream: 'stderr', text: 'café\n' }])
  expect(fetchMock).toHaveBeenCalledWith('/api/docker/service/app/logs?swarmId=cluster&tail=0',
    expect.objectContaining({ signal, headers: { Accept: 'text/event-stream' } }))
})

it('passes version query parameter on scale and restart requests when supplied', async () => {
  fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))
  await scaleApplication('swarm-1', 'ext-1', 4, 12)
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/ext-1/scale?swarmId=swarm-1&version=12',
    expect.objectContaining({ method: 'POST', body: JSON.stringify({ replicas: 4 }) }),
  )

  fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))
  await restartApplication({ agent: 'agent-1', swarm: 'swarm-r' }, 'ext-2', 'key-123', 19)
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/agents/agent-1/docker/service/ext-2/restart?swarmId=swarm-r&version=19',
    expect.objectContaining({ method: 'POST', headers: { 'Idempotency-Key': 'key-123' } }),
  )
})
