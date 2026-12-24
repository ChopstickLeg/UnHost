import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ApplicationSettings from '../ApplicationSettings.vue'
import type { Application } from '@/lib/applications'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()

const baseApp: Application = {
  id: 'svc-1',
  name: 'billing',
  managed: true,
  kind: 'web',
  version: 5,
  image: 'ghcr.io/team/billing@sha256:abc',
  digest: 'sha256:abc',
  desiredReplicas: 1,
  runningReplicas: 1,
  rolloutStatus: 'ready',
  rolloutMessage: null,
  taskErrors: [],
  registryCredentialId: null,
  settings: {
    environmentVariables: [
      { name: 'LOG_LEVEL', value: 'debug' },
    ],
    secrets: [
      {
        name: 'db_password',
        target: 'db_password',
        mountPath: '/run/secrets/db_password',
        version: 2,
        updatedAt: 1700000000000,
        secretId: 'sec-2',
        activeOnRunningTasks: false,
        activeVersion: 1,
      },
    ],
    activeEnvironmentVariables: [
      { name: 'LOG_LEVEL', value: 'info' },
    ],
    activeSecrets: [
      {
        name: 'db_password',
        target: 'db_password',
        mountPath: '/run/secrets/db_password',
        version: 1,
        updatedAt: 1700000000000,
        secretId: 'sec-1',
        activeOnRunningTasks: true,
        activeVersion: 1,
      },
    ],
    inSync: false,
    runningTaskCount: 1,
    runningTasksConsistent: true,
  },
}

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

it('displays desired and active settings, edits environment variables, and manages secrets without retaining values', async () => {
  const wrapper = mount(ApplicationSettings, {
    props: { swarmId: 'swarm-1', application: baseApp },
  })

  expect(wrapper.text()).toContain('Rollout pending')
  expect(wrapper.text()).toContain('LOG_LEVEL=debug')
  expect(wrapper.text()).toContain('Running: info')
  expect(wrapper.text()).toContain('/run/secrets/db_password')
  expect(wrapper.text()).toContain('v1 running → v2 rolling out')

  // Edit environment variables
  const editButton = wrapper.findAll('button').find(b => b.text().includes('Edit environment variables'))!
  await editButton.trigger('click')
  const envForm = wrapper.get('form[aria-label="Edit environment variables"]')
  const valueInput = envForm.findAll('input')[1]!
  await valueInput.setValue('warn')

  fetchMock.mockResolvedValueOnce(Response.json({ warnings: null }))
  await envForm.trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/env?swarmId=swarm-1&version=5',
    expect.objectContaining({
      method: 'PUT',
      body: JSON.stringify({ variables: [{ name: 'LOG_LEVEL', value: 'warn' }] }),
    }),
  )
  expect(wrapper.emitted('updated')).toHaveLength(1)

  // Add secret
  const addSecretBtn = wrapper.findAll('button').find(b => b.text().includes('Add secret'))!
  await addSecretBtn.trigger('click')
  const addForm = wrapper.get('form[aria-label="Add application secret"]')
  await addForm.get('#new-secret-name').setValue('api_token')
  await addForm.get('#new-secret-target').setValue('api.token')
  const secretInput = addForm.get('#new-secret-value')
  expect(secretInput.attributes('type')).toBe('password')
  await secretInput.setValue('super-secret-123')

  fetchMock.mockResolvedValueOnce(Response.json({
    secret: {
      name: 'api_token',
      target: 'api.token',
      mountPath: '/run/secrets/api.token',
      version: 1,
      updatedAt: 1700000001000,
      secretId: 'sec-3',
      activeOnRunningTasks: false,
      activeVersion: null,
    },
    warnings: null,
  }, { status: 201 }))
  await addForm.trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/secrets?swarmId=swarm-1&version=5',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ name: 'api_token', value: 'super-secret-123', target: 'api.token' }),
    }),
  )
  expect(wrapper.text()).not.toContain('super-secret-123')

  // Rotate secret
  const rotateBtn = wrapper.findAll('button').find(b => b.text().includes('Rotate'))!
  await rotateBtn.trigger('click')
  const rotateForm = wrapper.get('form[aria-label="Rotate secret db_password"]')
  await rotateForm.get('#rotate-secret-db_password').setValue('rotated-secret-456')

  fetchMock.mockResolvedValueOnce(Response.json({
    secret: { ...baseApp.settings!.secrets[0], version: 3, secretId: 'sec-4' },
    warnings: null,
  }))
  await rotateForm.trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/secrets/db_password/rotate?swarmId=swarm-1&version=5',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ value: 'rotated-secret-456' }),
    }),
  )
  expect(wrapper.text()).not.toContain('rotated-secret-456')

  // Remove secret requires confirmation
  const removeBtn = wrapper.findAll('button').find(b => b.text() === 'Remove')!
  await removeBtn.trigger('click')
  expect(wrapper.text()).toContain('Confirm secret removal')
  fetchMock.mockResolvedValueOnce(Response.json({ warnings: null }))
  const confirmBtn = wrapper.findAll('button').find(b => b.text().includes('Confirm secret removal'))!
  await confirmBtn.trigger('click')
  await flushPromises()
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/secrets/db_password?swarmId=swarm-1&version=5',
    expect.objectContaining({ method: 'DELETE' }),
  )
})

it('preserves captured concurrency state across background polling and renders mixed rollout states accurately', async () => {
  const mixedApp: Application = {
    ...baseApp,
    version: 10,
    settings: {
      environmentVariables: [
        { name: 'LOG_LEVEL', value: 'debug', activeStatus: 'mixed', runningValues: ['info', 'debug'] },
        { name: 'UNCHANGED_VAR', value: 'keep', activeStatus: 'active', runningValues: ['keep'] },
      ],
      secrets: [
        {
          name: 'db_password',
          target: 'db_password',
          mountPath: '/run/secrets/db_password',
          version: 2,
          updatedAt: 1700000000000,
          secretId: 'sec-2',
          activeOnRunningTasks: false,
          activeVersion: null,
          managed: true,
        },
        {
          name: 'ext_cert',
          target: 'ext_cert',
          mountPath: '/run/secrets/ext_cert',
          version: 1,
          updatedAt: null,
          secretId: 'ext-1',
          activeOnRunningTasks: true,
          activeVersion: 1,
          managed: false,
        },
      ],
      activeEnvironmentVariables: [
        { name: 'LOG_LEVEL', value: 'debug' },
        { name: 'LEGACY_FLAG', value: '1', runningValues: ['1', '2'] },
      ],
      activeSecrets: [
        {
          name: 'db_password',
          target: 'db_password',
          mountPath: '/run/secrets/db_password',
          version: 1,
          updatedAt: 1700000000000,
          secretId: 'sec-1',
          activeOnRunningTasks: false,
          activeVersion: null,
          managed: true,
        },
        {
          name: 'db_password',
          target: 'db_password',
          mountPath: '/run/secrets/db_password',
          version: 2,
          updatedAt: 1700000000000,
          secretId: 'sec-2',
          activeOnRunningTasks: false,
          activeVersion: null,
          managed: true,
        },
        {
          name: 'db_password',
          target: 'old_db_target',
          mountPath: '/run/secrets/old_db_target',
          version: 1,
          updatedAt: 1700000000000,
          secretId: 'sec-old-target',
          activeOnRunningTasks: false,
          activeVersion: null,
          managed: true,
        },
        {
          name: 'old_secret',
          target: 'old_secret',
          mountPath: '/run/secrets/old_secret',
          version: 1,
          updatedAt: 1700000000000,
          secretId: 'sec-old',
          activeOnRunningTasks: false,
          activeVersion: null,
          managed: true,
        },
      ],
      inSync: false,
      runningTaskCount: 2,
      runningTasksConsistent: false,
    },
  }

  const wrapper = mount(ApplicationSettings, {
    props: { swarmId: 'swarm-1', application: mixedApp },
  })

  expect(wrapper.text()).toContain('Rolling out (mixed: info, debug)')
  expect(wrapper.text()).toContain('UNCHANGED_VAR=keep')
  expect(wrapper.text()).toContain('Active')
  expect(wrapper.text()).toContain('LEGACY_FLAG=1, 2')
  expect(wrapper.text()).toContain('v1, v2 running → v2 rolling out')
  expect(wrapper.text()).toContain('External · active')
  expect(wrapper.text()).toContain('old_secret v1 (/run/secrets/old_secret)')
  expect(wrapper.text()).toContain('db_password v1 (/run/secrets/old_db_target)')
  // Only the managed secret gets Rotate / Remove controls.
  expect(wrapper.findAll('button').filter(b => b.text().includes('Rotate'))).toHaveLength(1)

  // Open Rotate at version 10 / sec-2, then simulate background poll advancing version to 11 with a new secretId sec-3.
  const rotateBtn = wrapper.findAll('button').find(b => b.text().includes('Rotate'))!
  await rotateBtn.trigger('click')
  await wrapper.get('#rotate-secret-db_password').setValue('typed-before-disappear')
  await wrapper.setProps({
    application: {
      ...mixedApp,
      version: 11,
      settings: {
        ...mixedApp.settings!,
        secrets: [{ ...mixedApp.settings!.secrets[0]!, version: 3, secretId: 'sec-3' }],
      },
    },
  })
  expect(wrapper.text()).toContain('This secret changed while the form was open.')
  const applyRotateBtn = wrapper.findAll('button').find(b => b.text().includes('Apply rotation'))!
  expect(applyRotateBtn.attributes('disabled')).toBeDefined()
  expect(fetchMock).not.toHaveBeenCalled()

  // If the secret disappears on background poll, the rotate form closes and clears typed value.
  await wrapper.setProps({
    application: {
      ...mixedApp,
      version: 11,
      settings: {
        ...mixedApp.settings!,
        secrets: [],
      },
    },
  })
  expect(wrapper.find('form[aria-label="Rotate secret db_password"]').exists()).toBe(false)

  // Restore sec-3, open Remove at version 11, advance version to 12 -> sends captured version 11 unless user clicks Use latest version.
  await wrapper.setProps({
    application: {
      ...mixedApp,
      version: 11,
      settings: {
        ...mixedApp.settings!,
        secrets: [{ ...mixedApp.settings!.secrets[0]!, version: 3, secretId: 'sec-3' }],
      },
    },
  })
  const removeBtn = wrapper.findAll('button').find(b => b.text() === 'Remove')!
  await removeBtn.trigger('click')
  await wrapper.setProps({
    application: {
      ...mixedApp,
      version: 12,
      settings: {
        ...mixedApp.settings!,
        secrets: [{ ...mixedApp.settings!.secrets[0]!, version: 3, secretId: 'sec-3' }],
      },
    },
  })
  expect(wrapper.text()).toContain('Use latest version')
  fetchMock.mockResolvedValueOnce(Response.json({ warnings: null }))
  const confirmBtn = wrapper.findAll('button').find(b => b.text().includes('Confirm secret removal'))!
  await confirmBtn.trigger('click')
  await flushPromises()
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/secrets/db_password?swarmId=swarm-1&version=11',
    expect.objectContaining({ method: 'DELETE' }),
  )
})

it('reloads latest environment variables instead of advancing version alone and shows partial new-secret rollout', async () => {
  const partialNewSecretApp: Application = {
    ...baseApp,
    version: 20,
    settings: {
      environmentVariables: [{ name: 'LOG_LEVEL', value: 'info' }],
      secrets: [
        {
          name: 'fresh_secret',
          target: 'fresh_secret',
          mountPath: '/run/secrets/fresh_secret',
          version: 1,
          updatedAt: 1700000000000,
          secretId: 'sec-fresh',
          activeOnRunningTasks: false,
          activeVersion: null,
          managed: true,
        },
      ],
      activeEnvironmentVariables: [{ name: 'LOG_LEVEL', value: 'info' }],
      activeSecrets: [
        {
          name: 'fresh_secret',
          target: 'fresh_secret',
          mountPath: '/run/secrets/fresh_secret',
          version: 1,
          updatedAt: 1700000000000,
          secretId: 'sec-fresh',
          activeOnRunningTasks: false,
          activeVersion: null,
          managed: true,
        },
      ],
      inSync: false,
      runningTaskCount: 2,
      runningTasksConsistent: false,
    },
  }

  const wrapper = mount(ApplicationSettings, {
    props: { swarmId: 'swarm-1', application: partialNewSecretApp },
  })
  expect(wrapper.text()).toContain('v1 rolling out (partial)')
  expect(wrapper.text()).not.toContain('v1 running → v1 rolling out')

  // When some running tasks omit specs (taskSpecsComplete: false) while others report active settings,
  // UI must report partially unavailable state rather than claiming mixed settings or partial rollout.
  await wrapper.setProps({
    application: {
      ...partialNewSecretApp,
      settings: {
        ...partialNewSecretApp.settings!,
        taskSpecsComplete: false,
      },
    },
  })
  expect(wrapper.text()).toContain('Active settings partially unavailable')
  expect(wrapper.text()).not.toContain('running tasks have mixed settings')
  expect(wrapper.text()).toContain('v1 active state partially unavailable')
  expect(wrapper.text()).not.toContain('v1 rolling out (partial)')
  expect(wrapper.text()).toContain('Active state unknown')

  // When running tasks lack spec (activeSecrets: null), secret badge reports unknown active state.
  await wrapper.setProps({
    application: {
      ...partialNewSecretApp,
      settings: {
        ...partialNewSecretApp.settings!,
        activeEnvironmentVariables: null,
        activeSecrets: null,
        runningTaskCount: 1,
        taskSpecsComplete: false,
      },
    },
  })
  expect(wrapper.text()).toContain('v1 active state unknown')
  await wrapper.setProps({ application: partialNewSecretApp })

  // Open env editor at version 20 and edit LOG_LEVEL.
  const editBtn = wrapper.findAll('button').find(b => b.text().includes('Edit environment variables'))!
  await editBtn.trigger('click')
  const envForm = wrapper.get('form[aria-label="Edit environment variables"]')
  await envForm.findAll('input')[1]!.setValue('draft-value')

  // Concurrent change adds ANOTHER_VAR and bumps version to 21.
  await wrapper.setProps({
    application: {
      ...partialNewSecretApp,
      version: 21,
      settings: {
        ...partialNewSecretApp.settings!,
        environmentVariables: [
          { name: 'LOG_LEVEL', value: 'info' },
          { name: 'ANOTHER_VAR', value: 'from-other-operator' },
        ],
      },
    },
  })
  expect(wrapper.text()).toContain('Reload latest environment (discards edits)')

  const reloadBtn = wrapper.findAll('button').find(b => b.text().includes('Reload latest environment'))!
  await reloadBtn.trigger('click')

  fetchMock.mockResolvedValueOnce(Response.json({ warnings: null }))
  await envForm.trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/docker/service/svc-1/env?swarmId=swarm-1&version=21',
    expect.objectContaining({
      method: 'PUT',
      body: JSON.stringify({
        variables: [
          { name: 'LOG_LEVEL', value: 'info' },
          { name: 'ANOTHER_VAR', value: 'from-other-operator' },
        ],
      }),
    }),
  )
})
