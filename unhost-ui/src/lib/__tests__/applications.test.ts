import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { followApplicationLogs, inspectApplication, listApplications } from '../applications'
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
