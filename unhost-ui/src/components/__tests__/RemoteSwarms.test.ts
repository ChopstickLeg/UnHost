import { afterEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import RemoteSwarms from '../RemoteSwarms.vue'

enableAutoUnmount(afterEach)
afterEach(() => vi.unstubAllGlobals())

it('clears the enrollment secret and targets the newly enrolled agent for swarm initialization', async () => {
  const agent = {
    clusterId: 'remote-2', hostname: 'host', label: null, agentVersion: '1', connected: true, revoked: false,
  }
  const standalone = { state: 'standalone', engineVersion: '28', swarmId: null, imported: false, nodes: [] }
  const fetchMock = vi.fn<typeof fetch>()
    .mockResolvedValueOnce(Response.json([]))
    .mockResolvedValueOnce(Response.json({
      clusterId: agent.clusterId, token: 'secret-token', caFingerprintSha256: 'pinned-ca', caCertificateBase64: 'public-cert',
      expiresAt: new Date(Date.now() + 60000).toISOString(),
    }))
    .mockResolvedValueOnce(Response.json([{ ...agent, clusterId: 'remote-1' }, agent]))
    .mockResolvedValueOnce(Response.json(standalone))
    .mockResolvedValueOnce(Response.json({ swarmId: 'swarm' }))
    .mockResolvedValueOnce(Response.json({ ...standalone, state: 'manager', imported: true, swarmId: 'swarm' }))
  vi.stubGlobal('fetch', fetchMock)
  const wrapper = mount(RemoteSwarms, { global: { stubs: { RouterLink: true, AgentPkiPanel: true } } })
  await flushPromises()
  const click = async (text: string) => {
    await wrapper.findAll('button').find(button => button.text() === text)!.trigger('click')
    await flushPromises()
  }
  await click('Add remote swarm')
  await wrapper.get('form').trigger('submit')
  await flushPromises()
  const enrollmentText = wrapper.text()
  expect(enrollmentText).toContain('curl -fsSL https://raw.githubusercontent.com/ChopstickLeg/UnHost/main/install-agent.sh | sudo env')
  expect(enrollmentText).toContain("UNHOST_CONTROL_PLANE_URL='https://localhost:8443'")
  expect(enrollmentText).toContain("UNHOST_CA_FINGERPRINT='pinned-ca'")
  expect(enrollmentText).toContain("UNHOST_CA_CERTIFICATE='public-cert'")
  expect(enrollmentText).toContain("UNHOST_JOIN_TOKEN='secret-token'")
  expect(enrollmentText).toContain("UNHOST_CLUSTER_ID='remote-2'")
  expect(enrollmentText).not.toContain('docker build')
  expect(enrollmentText).not.toContain('unhost-agent:local')
  await click('Refresh agents')
  expect(wrapper.text()).not.toContain('secret-token')
  await wrapper.get('#advertise-address').setValue('10.0.0.5')
  await wrapper.get('form').trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenCalledWith('/api/agents/remote-2/swarm/init', expect.objectContaining({
    method: 'POST', body: JSON.stringify({ advertiseAddress: '10.0.0.5' }),
  }))
  expect(fetchMock).toHaveBeenLastCalledWith('/api/agents/remote-2/cluster', expect.anything())
  expect(wrapper.text()).toContain('Swarm manager')
})
