import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ApplicationStorage from '../ApplicationStorage.vue'
import ClusterVolumesPanel from '../ClusterVolumesPanel.vue'
import type { Application } from '@/lib/applications'
import type { ClusterNode } from '@/lib/cluster'
import type { SwarmVolume } from '@/lib/volumes'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()

const nodes: ClusterNode[] = [
  { id: 'node-mgr', hostname: 'manager-1', role: 'manager', readiness: 'ready', availability: 'active' },
  { id: 'node-w1', hostname: 'worker-1', role: 'worker', readiness: 'down', availability: 'active' },
  { id: 'node-w2', hostname: 'worker-2', role: 'worker', readiness: 'ready', availability: 'active' },
]

const baseApp: Application = {
  id: 'svc-1',
  name: 'postgres',
  managed: true,
  kind: 'worker',
  version: 7,
  image: 'postgres:17@sha256:abc',
  digest: 'sha256:abc',
  desiredReplicas: 1,
  runningReplicas: 0,
  rolloutStatus: 'waiting',
  rolloutMessage: "Waiting for storage node 'worker-1' (node-w1), which is currently 'down'.",
  taskErrors: [],
  storage: {
    volumes: [
      { volumeName: 'pg-data', mountPath: '/var/lib/postgresql/data', readOnly: false },
      { volumeName: 'pg-wal', mountPath: '/wal', readOnly: false },
    ],
    storageNodeId: 'node-w1',
    storageNodeHostname: 'worker-1',
    storageNodeStatus: 'unavailable',
    storageNodeAvailability: 'active',
    storageNodeReadiness: 'down',
    waitingReason: "Waiting for storage node 'worker-1' (node-w1), which is currently 'down'. The application stays pinned so Swarm does not start it with an empty volume on another node.",
    singleWriterEnforced: true,
    updateOrder: 'stop-first',
  },
}

const sampleVolumes: SwarmVolume[] = [
  {
    name: 'pg-data',
    storageNodeId: 'node-w1',
    storageNodeHostname: 'worker-1',
    storageNodeStatus: 'unavailable',
    attachedApplicationName: 'postgres',
    attachedServiceId: 'svc-1',
    mountPath: '/var/lib/postgresql/data',
    lastApplicationName: 'postgres',
    existsOnConnectedManager: false,
    canDeleteViaApi: false,
    deleteHint: "Attached to 'postgres'. Detach or remove the application before deleting this volume.",
    createdAt: 1700000000000,
  },
  {
    name: 'retained-uploads',
    storageNodeId: 'node-mgr',
    storageNodeHostname: 'manager-1',
    storageNodeStatus: 'ready',
    attachedApplicationName: null,
    attachedServiceId: null,
    mountPath: null,
    lastApplicationName: 'blog',
    existsOnConnectedManager: true,
    canDeleteViaApi: true,
    deleteHint: null,
    createdAt: 1700000001000,
  },
  {
    name: 'worker-archive',
    storageNodeId: 'node-w2',
    storageNodeHostname: 'worker-2',
    storageNodeStatus: 'ready',
    attachedApplicationName: null,
    attachedServiceId: null,
    mountPath: null,
    lastApplicationName: 'notes',
    existsOnConnectedManager: false,
    canDeleteViaApi: false,
    deleteHint: "Volume data resides on worker node 'worker-2'. Run 'docker volume rm worker-archive' on that node, then forget this record.",
    createdAt: 1700000002000,
  },
]

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => vi.unstubAllGlobals())

it('displays multiple mounted volumes, storage node, waiting explanation, and saves reattachment to another node', async () => {
  fetchMock.mockResolvedValueOnce(Response.json({ warnings: null }))

  const wrapper = mount(ApplicationStorage, {
    props: {
      swarmId: 'swarm-1',
      application: baseApp,
      nodes,
      volumes: sampleVolumes,
    },
  })

  expect(wrapper.text()).toContain('Single writer · stop-first')
  expect(wrapper.text()).toContain('pg-data')
  expect(wrapper.text()).toContain('/var/lib/postgresql/data')
  expect(wrapper.text()).toContain('pg-wal')
  expect(wrapper.text()).toContain('/wal')
  expect(wrapper.text()).toContain('worker-1 (node-w1)')
  expect(wrapper.get('[role="alert"]').text()).toContain("Waiting for storage node 'worker-1'")

  await wrapper.findAll('button').find(b => b.text().includes('Edit volumes'))!.trigger('click')
  // Keep original pinned node selected when opening the editor; changing node requires explicit relocation confirmation.
  expect((wrapper.get('#app-storage-node').element as HTMLSelectElement).value).toBe('node-w1')
  await wrapper.get('#app-storage-node').setValue('node-w2')
  const saveButton = wrapper.findAll('button').find(b => b.text().includes('Save storage volumes'))!
  expect(saveButton.attributes('disabled')).toBeDefined()
  await wrapper.get('#confirm-storage-relocation').setValue(true)
  expect(saveButton.attributes('disabled')).toBeUndefined()
  // Switching destination node again resets the relocation confirmation checkbox.
  await wrapper.get('#app-storage-node').setValue('node-mgr')
  expect(saveButton.attributes('disabled')).toBeDefined()
  await wrapper.get('#app-storage-node').setValue('node-w2')
  await wrapper.get('#confirm-storage-relocation').setValue(true)
  await wrapper.get('form[aria-label="Configure application storage volumes"]').trigger('submit')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/docker/service/svc-1/volumes?swarmId=swarm-1&version=7',
    expect.objectContaining({
      method: 'PUT',
      body: JSON.stringify({
        storageNodeId: 'node-w2',
        volumes: [
          { volumeName: 'pg-data', mountPath: '/var/lib/postgresql/data', readOnly: false },
          { volumeName: 'pg-wal', mountPath: '/wal', readOnly: false },
        ],
      }),
    }),
  )
  expect(wrapper.emitted('updated')).toHaveLength(1)
})

it('preserves a missing storage node selection instead of silently switching to another node', async () => {
  const missingNodeApp: Application = {
    ...baseApp,
    storage: {
      ...baseApp.storage!,
      storageNodeId: 'node-gone',
      storageNodeHostname: 'worker-gone',
      storageNodeStatus: 'missing',
    },
  }

  const wrapper = mount(ApplicationStorage, {
    props: {
      swarmId: 'swarm-1',
      application: missingNodeApp,
      nodes,
      volumes: sampleVolumes,
    },
  })

  await wrapper.findAll('button').find(b => b.text().includes('Edit volumes'))!.trigger('click')
  expect((wrapper.get('#app-storage-node').element as HTMLSelectElement).value).toBe('node-gone')
})

it('shows detached retained volumes and handles separate deletion and worker forget actions', async () => {
  fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))
  fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))

  const wrapper = mount(ClusterVolumesPanel, {
    props: {
      swarmId: 'swarm-1',
      nodes,
      volumes: sampleVolumes,
    },
  })

  expect(wrapper.text()).toContain('2 detached · 1 attached')
  expect(wrapper.text()).toContain('retained-uploads')
  expect(wrapper.text()).toContain('Last used by blog')
  expect(wrapper.text()).toContain('docker volume rm worker-archive')

  // Manager-local detached volume: Delete volume -> Confirm delete volume
  await wrapper.findAll('button').find(b => b.text().includes('Delete volume'))!.trigger('click')
  await wrapper.findAll('button').find(b => b.text().includes('Confirm delete volume'))!.trigger('click')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/docker/volumes/retained-uploads?swarmId=swarm-1',
    expect.objectContaining({ method: 'DELETE' }),
  )

  // Worker-local detached volume: Forget record -> Confirm forget record (?forgetOnly=true)
  await wrapper.findAll('button').find(b => b.text().includes('Forget record'))!.trigger('click')
  await wrapper.findAll('button').find(b => b.text().includes('Confirm forget record'))!.trigger('click')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/docker/volumes/worker-archive?swarmId=swarm-1&forgetOnly=true',
    expect.objectContaining({ method: 'DELETE' }),
  )
  expect(wrapper.emitted('updated')).toHaveLength(2)
})
