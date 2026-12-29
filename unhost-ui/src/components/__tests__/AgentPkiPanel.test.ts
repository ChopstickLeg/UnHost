import { afterEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import AgentPkiPanel from '../AgentPkiPanel.vue'

enableAutoUnmount(afterEach)
afterEach(() => vi.unstubAllGlobals())

function pkiStatus(overrides: Record<string, unknown> = {}) {
  return {
    rotationPhase: 'steady',
    activeCaFingerprintSha256: 'a'.repeat(64),
    activeCaExpiresAt: '2036-12-29T00:00:00Z',
    nextCaFingerprintSha256: null,
    nextCaExpiresAt: null,
    previousCaFingerprintSha256: null,
    previousCaExpiresAt: null,
    serverCertificateSerial: 'SERIAL-1',
    serverCertificateExpiresAt: '2028-12-29T00:00:00Z',
    serverCertificateSans: ['localhost', 'unhost', '127.0.0.1', '::1'],
    readyToPromote: false,
    readyToRetire: false,
    agents: [],
    ...overrides,
  }
}

it('renews server cert and walks through the 3-stage CA rotation flow', async () => {
  const fetchMock = vi.fn<typeof fetch>()
    .mockResolvedValueOnce(Response.json(pkiStatus()))
    .mockResolvedValueOnce(Response.json(pkiStatus({ serverCertificateSerial: 'SERIAL-2' })))
    .mockResolvedValueOnce(Response.json(pkiStatus({
      rotationPhase: 'staged',
      nextCaFingerprintSha256: 'b'.repeat(64),
      nextCaExpiresAt: '2036-12-30T00:00:00Z',
      readyToPromote: true,
      agents: [{
        clusterId: 'c1',
        label: 'prod',
        hostname: 'prod-1',
        connected: true,
        supportsTrustBundleSync: true,
        hasStagedCa: true,
        usingActiveCa: true,
        certificateExpiresAt: '2027-03-01T00:00:00Z',
      }],
    })))
    .mockResolvedValueOnce(Response.json(pkiStatus({
      rotationPhase: 'transitioning',
      activeCaFingerprintSha256: 'b'.repeat(64),
      previousCaFingerprintSha256: 'a'.repeat(64),
      previousCaExpiresAt: '2036-12-29T00:00:00Z',
      serverCertificateSerial: 'SERIAL-3',
      readyToRetire: true,
      agents: [{
        clusterId: 'c1',
        label: 'prod',
        hostname: 'prod-1',
        connected: true,
        supportsTrustBundleSync: true,
        hasStagedCa: false,
        usingActiveCa: true,
        certificateExpiresAt: '2027-03-02T00:00:00Z',
      }],
    })))
    .mockResolvedValueOnce(Response.json(pkiStatus({
      rotationPhase: 'steady',
      activeCaFingerprintSha256: 'b'.repeat(64),
      serverCertificateSerial: 'SERIAL-3',
    })))
  vi.stubGlobal('fetch', fetchMock)

  const wrapper = mount(AgentPkiPanel)
  await flushPromises()
  expect(wrapper.get('[data-testid="server-cert-serial"]').text()).toContain('SERIAL-1')

  const click = async (text: string) => {
    const button = wrapper.findAll('button').find(btn => btn.text().trim() === text)
    expect(button, `Expected button "${text}"`).toBeTruthy()
    await button!.trigger('click')
    await flushPromises()
  }

  await click('Renew server cert')
  expect(wrapper.get('[data-testid="server-cert-serial"]').text()).toContain('SERIAL-2')

  await click('Rotate root CA')
  expect(wrapper.text()).toContain('Staged (dual-CA bundle)')
  expect(wrapper.text()).toContain('Dual-CA bundle synced')

  await click('Promote new CA')
  expect(wrapper.text()).toContain('Transitioning (renewing agents)')
  expect(wrapper.text()).toContain('Renewed onto new CA')

  await click('Retire previous CA')
  expect(wrapper.text()).toContain('Steady')
  expect(fetchMock).toHaveBeenLastCalledWith('/api/agents/pki/ca/retire', expect.objectContaining({
    method: 'POST',
    body: JSON.stringify({ force: false }),
  }))
})
