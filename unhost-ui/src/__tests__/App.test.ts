import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import App from '../App.vue'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '../router'
import { session } from '../lib/session'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()
const email = 'operator@example.com'
const disconnectedCluster = {
  state: 'disconnected',
  engineVersion: null,
  swarmId: null,
  imported: false,
  nodes: [],
}

function json(data: unknown, status = 200) {
  return new Response(JSON.stringify(data), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

beforeEach(() => {
  session.value = { kind: 'unknown' }
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})

async function mountAt(path = '/') {
  const router = createAppRouter(createMemoryHistory())
  await router.push(path)
  const wrapper = mount(App, { global: { plugins: [router] } })
  await router.isReady()
  await flushPromises()
  return { wrapper, router }
}

describe('operator UI integration', () => {
  it('keeps application and route requests on the remote swarm across navigation', async () => {
    session.value = { kind: 'signed-in', operator: { email } }
    fetchMock
      .mockResolvedValueOnce(json([]))
      .mockResolvedValueOnce(json([]))
      .mockResolvedValueOnce(json({ ...disconnectedCluster, state: 'manager', imported: true, swarmId: 'swarm-a', nodes: [] }))
      .mockResolvedValueOnce(json([]))
    const { wrapper } = await mountAt('/remote-swarms/eu/swarm-a/applications')
    const routes = wrapper.get('a[href="/remote-swarms/eu/swarm-a/routes"]')
    fetchMock.mockResolvedValueOnce(json([{
      id: 'app', name: 'site', managed: true, kind: 'web', image: 'nginx', digest: null,
      desiredReplicas: 1, runningReplicas: 1, rolloutStatus: 'running', rolloutMessage: null, taskErrors: [],
    }])).mockResolvedValueOnce(json({ configured: false, dnsAddresses: [] }))
    await routes.trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.map(([url]) => url)).toEqual([
      '/api/agents/eu/docker/services?swarmId=swarm-a',
      '/api/agents/eu/docker/volumes?swarmId=swarm-a',
      '/api/agents/eu/cluster',
      '/api/registries',
      '/api/agents/eu/docker/services?swarmId=swarm-a',
      '/api/agents/eu/caddy/site?swarmId=swarm-a',
    ])
  })

  it('publishes a web route, shows probe errors and confirms removal', async () => {
    const web = {
      id: 'app', name: 'site', managed: true, kind: 'web', image: 'nginx', digest: null,
      desiredReplicas: 1, runningReplicas: 1, rolloutStatus: 'running', rolloutMessage: null, taskErrors: [],
    }
    const empty = { configured: false, dnsAddresses: [], hostname: null, port: null }
    fetchMock.mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json({ ...disconnectedCluster, state: 'manager', imported: true, swarmId: 'swarm' }))
      .mockResolvedValueOnce(json([{ ...web, name: 'worker', kind: 'worker' }, web]))
      .mockResolvedValueOnce(json(empty))
    const { wrapper } = await mountAt('/routes')
    expect(fetchMock).toHaveBeenLastCalledWith('/api/caddy/site?swarmId=swarm', expect.anything())
    await wrapper.get('#hostname').setValue('site.example.com')
    await wrapper.get('#port').setValue('8080')
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(json({
        configured: true, hostname: 'site.example.com', port: 8080, dnsAddresses: ['192.0.2.1'],
        httpStatus: 502, portError: 'Check the internal port.',
      }))
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/caddy?swarmId=swarm', expect.objectContaining({
      method: 'POST', body: JSON.stringify({ name: 'site', hostname: 'site.example.com', port: 8080, serviceId: 'app' }),
    }))
    expect(wrapper.text()).toContain('HTTP 502')
    expect(wrapper.text()).toContain('Check the internal port.')
    const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)!
    await button('Remove route').trigger('click')
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 })).mockResolvedValueOnce(json(empty))
    await button('Confirm removal').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/caddy/site?swarmId=swarm&serviceId=app', expect.objectContaining({ method: 'DELETE' }))
    expect(wrapper.text()).toContain('No public hostname')
  })

  it('offers Set up ingress on an imported cluster when ingress is not ready', async () => {
    const importedNoIngress = {
      ...disconnectedCluster, state: 'manager', imported: true, swarmId: 'swarm',
      ingressReady: false, ingressError: 'Caddy ingress service is not provisioned yet.',
    }
    const importedReady = { ...importedNoIngress, ingressReady: true, ingressError: null }
    fetchMock.mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json(importedNoIngress))
    const { wrapper } = await mountAt('/cluster')
    expect(wrapper.text()).toContain('Caddy ingress service is not provisioned yet.')
    const setupButton = wrapper.findAll('button').find(item => item.text() === 'Set up ingress')
    expect(setupButton).toBeDefined()
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(json(importedReady))
    await setupButton!.trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith('/api/docker/import', expect.objectContaining({ method: 'POST' }))
    expect(wrapper.text()).not.toContain('Set up ingress')
  })

  it('clears stale route details when refresh switches the selected web application', async () => {
    const appA = {
      id: 'app-a', name: 'alpha', managed: true, kind: 'web', image: 'nginx', digest: null,
      desiredReplicas: 1, runningReplicas: 1, rolloutStatus: 'running', rolloutMessage: null, taskErrors: [],
    }
    const appB = { ...appA, id: 'app-b', name: 'beta' }
    fetchMock.mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json({ ...disconnectedCluster, state: 'manager', imported: true, swarmId: 'swarm' }))
      .mockResolvedValueOnce(json([appA, appB]))
      .mockResolvedValueOnce(json({
        configured: true, hostname: 'alpha.example.com', port: 8080, dnsAddresses: ['192.0.2.1'], httpStatus: 200,
      }))
    const { wrapper } = await mountAt('/routes')
    expect(wrapper.text()).toContain('alpha.example.com')

    // On refresh, alpha is gone and beta's route check fails; alpha's hostname must not leak onto beta.
    fetchMock.mockResolvedValueOnce(json([appB]))
      .mockResolvedValueOnce(new Response(JSON.stringify({ detail: 'Caddy unreachable' }), {
        status: 502, headers: { 'Content-Type': 'application/json' },
      }))
    const refreshButton = wrapper.findAll('button').find(item => item.text().includes('Refresh'))!
    await refreshButton.trigger('click')
    await flushPromises()
    expect(wrapper.text()).not.toContain('alpha.example.com')
    expect(wrapper.text()).toContain('Caddy unreachable')
  })

  it('loads applications after importing a Swarm and refreshes the list with the cluster', async () => {
    const manager = {
      state: 'manager', engineVersion: '28.5.0', swarmId: 'swarm', imported: false, nodes: [],
    }
    fetchMock.mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json(manager))
    const { wrapper } = await mountAt()
    expect(wrapper.text()).toContain('Initialize or import the local Swarm cluster below')
    expect(fetchMock).toHaveBeenCalledTimes(3)

    const clusterPanel = wrapper.get('[aria-labelledby="cluster-heading"]')
    const importButton = clusterPanel.findAll('button').find(button => button.text() === 'Import Swarm')
    if (!importButton) throw new Error('Missing import action')
    const imported = { ...manager, imported: true }
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(json(imported))
      .mockResolvedValueOnce(json([]))
      .mockResolvedValueOnce(json([]))
      .mockResolvedValueOnce(json([]))
    await importButton.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('No applications or external services')
    expect(fetchMock).toHaveBeenCalledWith('/api/docker/services?swarmId=swarm', expect.anything())

    fetchMock.mockResolvedValueOnce(json(imported)).mockResolvedValueOnce(json([])).mockResolvedValueOnce(json([]))
    await clusterPanel.get('button').trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledTimes(11)
    expect(fetchMock).toHaveBeenCalledWith('/api/docker/services?swarmId=swarm', expect.anything())
    expect(fetchMock).toHaveBeenCalledWith('/api/docker/volumes?swarmId=swarm', expect.anything())

    fetchMock.mockResolvedValueOnce(json(disconnectedCluster))
    await clusterPanel.get('button').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('Initialize or import the local Swarm cluster below')
    expect(fetchMock).toHaveBeenCalledTimes(12)
  })

  it('creates an account, signs in, and signs out through the real auth client', async () => {
    fetchMock.mockResolvedValueOnce(json({ setupComplete: false }))
    const { wrapper, router } = await mountAt()
    expect(router.currentRoute.value.path).toBe('/setup')
    expect(wrapper.get('h1').text()).toBe('Set up UnHost')
    expect(wrapper.text()).not.toContain('Dashboard')
    await wrapper.get('#email').setValue(` ${email} `)
    await wrapper.get('#password').setValue('Password123!')
    await wrapper.get('#setup-key').setValue('bootstrap-secret')
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 201 }))

    await wrapper.get('form').trigger('submit')
    await flushPromises()

    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      '/api/auth/setup',
      expect.objectContaining({
        body: JSON.stringify({
          email,
          password: 'Password123!',
          bootstrapSecret: 'bootstrap-secret',
        }),
      }),
    )
    expect(wrapper.get('h1').text()).toBe('Sign in')
    expect(router.currentRoute.value.path).toBe('/login')
    expect(wrapper.find('#setup-key').exists()).toBe(false)
    expect(wrapper.get('[role="status"]').text()).toContain('Account created')
    await wrapper.get('#email').setValue(email)
    await wrapper.get('#password').setValue('Password123!')
    fetchMock
      .mockResolvedValueOnce(new Response())
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json(disconnectedCluster))

    await wrapper.get('form').trigger('submit')
    await flushPromises()

    expect(wrapper.get('h1').text()).toBe('Dashboard')
    expect(router.currentRoute.value.path).toBe('/')
    expect(wrapper.get('header a').attributes('href')).toBe('/')
    expect(wrapper.text()).toContain(email)
    expect(wrapper.text()).toContain('Local cluster')
    fetchMock.mockResolvedValueOnce(new Response())
    await wrapper.get('button').trigger('click')
    await flushPromises()
    expect(wrapper.get('h1').text()).toBe('Sign in')
    expect(wrapper.text()).not.toContain('Dashboard')
    expect(router.currentRoute.value.path).toBe('/login')
    await router.push('/')
    expect(router.currentRoute.value.path).toBe('/login')
    expect(wrapper.get('h1').text()).toBe('Sign in')
  })

  it('restores an existing session without showing the login form', async () => {
    fetchMock
      .mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json(disconnectedCluster))
    const { wrapper, router } = await mountAt('/')
    expect(router.currentRoute.value.path).toBe('/')
    expect(wrapper.get('h1').text()).toBe('Dashboard')
    expect(wrapper.text()).toContain(email)
    expect(wrapper.text()).toContain('Local cluster')
    expect(wrapper.find('form').exists()).toBe(false)
  })

  it('hides the dashboard from an anonymous operator and prevents duplicate sign-in', async () => {
    fetchMock
      .mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(new Response(null, { status: 401 }))
    const { wrapper } = await mountAt('/')
    expect(wrapper.get('h1').text()).toBe('Sign in')
    expect(wrapper.text()).not.toContain('Dashboard')
    await wrapper.get('#email').setValue(email)
    await wrapper.get('#password').setValue('wrong-password')
    let finishSignIn = () => {}
    const pending = new Promise<void>((resolve) => {
      finishSignIn = resolve
    })
    fetchMock.mockImplementationOnce(async () => {
      await pending
      return new Response(null, { status: 401 })
    })

    await wrapper.get('form').trigger('submit')
    await wrapper.get('form').trigger('submit')

    expect(fetchMock).toHaveBeenCalledTimes(3)
    expect(wrapper.get('button').attributes('disabled')).toBeDefined()
    finishSignIn()
    await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toContain('email or password is incorrect')
    expect(wrapper.get('h1').text()).toBe('Sign in')
    expect(wrapper.get('button').attributes('disabled')).toBeUndefined()
  })

  it('can retry a failed initial status request', async () => {
    fetchMock.mockRejectedValueOnce(new TypeError('offline'))
    const { wrapper } = await mountAt('/')
    expect(wrapper.get('[role="alert"]').text()).toContain('Cannot reach UnHost')
    fetchMock
      .mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(new Response(null, { status: 401 }))
    await wrapper.get('button').trigger('click')
    await flushPromises()
    expect(wrapper.get('h1').text()).toBe('Sign in')
  })

  it('preserves the deployment form during a failed cluster refresh', async () => {
    fetchMock
      .mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json({ ...disconnectedCluster, state: 'manager', swarmId: 'swarm', imported: true }))
      .mockResolvedValueOnce(json([]))
    const { wrapper } = await mountAt('/')
    await wrapper.get('#application-name').setValue('in-progress')
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 503 }))
    await wrapper.get('[aria-labelledby="cluster-heading"] button').trigger('click')
    await flushPromises()
    expect(wrapper.get('[aria-labelledby="cluster-heading"] [role="alert"]').text())
      .toContain('Unable to complete the cluster request')
    expect(wrapper.get('#application-name').element).toHaveProperty('value', 'in-progress')
    expect(wrapper.get('#deploy-application').isVisible()).toBe(true)
  })

  it('keeps the dashboard visible when sign-out fails', async () => {
    fetchMock
      .mockResolvedValueOnce(json({ setupComplete: true }))
      .mockResolvedValueOnce(json({ email }))
      .mockResolvedValueOnce(json(disconnectedCluster))
    const { wrapper } = await mountAt('/')
    fetchMock.mockResolvedValueOnce(new Response(null, { status: 500 }))
    await wrapper.get('button').trigger('click')
    await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toContain('Unable to sign out')
    expect(wrapper.get('h1').text()).toBe('Dashboard')
  })

  it.each([
    {
      name: 'login before setup',
      path: '/login',
      setupComplete: false,
      signedIn: false,
      destination: '/setup',
      heading: 'Set up UnHost',
    },
    {
      name: 'dashboard before setup',
      path: '/',
      setupComplete: false,
      signedIn: false,
      destination: '/setup',
      heading: 'Set up UnHost',
    },
    {
      name: 'setup after completion',
      path: '/setup',
      setupComplete: true,
      signedIn: false,
      destination: '/login',
      heading: 'Sign in',
    },
    {
      name: 'dashboard without a session',
      path: '/',
      setupComplete: true,
      signedIn: false,
      destination: '/login',
      heading: 'Sign in',
    },
    {
      name: 'setup with a session',
      path: '/setup',
      setupComplete: true,
      signedIn: true,
      destination: '/',
      heading: 'Dashboard',
    },
    {
      name: 'login with a session',
      path: '/login',
      setupComplete: true,
      signedIn: true,
      destination: '/',
      heading: 'Dashboard',
    },
    {
      name: 'cluster URL with a session',
      path: '/cluster',
      setupComplete: true,
      signedIn: true,
      destination: '/cluster',
      heading: 'Dashboard',
    },
  ])('redirects $name', async ({ path, setupComplete, signedIn, destination, heading }) => {
    fetchMock.mockResolvedValueOnce(json({ setupComplete }))
    if (setupComplete) {
      fetchMock.mockResolvedValueOnce(
        signedIn ? json({ email }) : new Response(null, { status: 401 }),
      )
      if (signedIn) fetchMock.mockResolvedValueOnce(json(disconnectedCluster))
    }
    const { wrapper, router } = await mountAt(path)
    expect(router.currentRoute.value.path).toBe(destination)
    expect(wrapper.get('h1').text()).toBe(heading)
  })

  it('shows a 404 for an unknown URL and lets the operator go home', async () => {
    const { wrapper, router } = await mountAt('/does/not/exist')
    expect(wrapper.get('h1').text()).toContain('404')
    expect(router.currentRoute.value.path).toBe('/does/not/exist')
    expect(fetchMock).not.toHaveBeenCalled()
    fetchMock.mockResolvedValueOnce(json({ setupComplete: false }))
    await wrapper.get('a').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.path).toBe('/setup')
    expect(wrapper.get('h1').text()).toBe('Set up UnHost')
  })
})
