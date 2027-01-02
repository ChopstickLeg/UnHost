import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ApplicationDeployments from '../ApplicationDeployments.vue'
import type { Application } from '@/lib/applications'
import type { ApplicationDeployment, ApplicationDeploymentHistory } from '@/lib/deployments'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()

const baseApp: Application = {
  id: 'svc-1',
  name: 'billing',
  managed: true,
  kind: 'web',
  version: 5,
  image: 'ghcr.io/team/app@sha256:2222222222222222222222222222222222222222222222222222222222222222',
  digest: 'sha256:2222222222222222222222222222222222222222222222222222222222222222',
  desiredReplicas: 1,
  runningReplicas: 1,
  rolloutStatus: 'ready',
  rolloutMessage: null,
  taskErrors: [],
  registryCredentialId: null,
}

const workingV1: ApplicationDeployment = {
  id: 'dep-1',
  swarmId: 'swarm-1',
  applicationName: 'billing',
  serviceId: 'svc-1',
  configVersion: 1,
  trigger: 'git_deploy',
  image: 'ghcr.io/team/app@sha256:1111111111111111111111111111111111111111111111111111111111111111',
  imageDigest: 'sha256:1111111111111111111111111111111111111111111111111111111111111111',
  gitCommit: 'abcdef1234567890abcdef1234567890abcdef12',
  gitRef: 'main',
  gitBuildId: 'build-1',
  registryCredentialId: null,
  sourceDeploymentId: null,
  sourceConfigVersion: null,
  status: 'succeeded',
  isLastWorking: false,
  failureReason: null,
  recoveryStatus: 'none',
  recoveryTargetDeploymentId: null,
  recoveryTargetConfigVersion: null,
  recoveryMessage: null,
  notes: null,
  environmentVariables: [{ name: 'LOG_LEVEL', value: 'info' }],
  secrets: [{ name: 'db_password', target: 'db_password', mountPath: '/run/secrets/db_password', version: 1, secretId: 'sec-1' }],
  desiredReplicas: 1,
  createdAt: 1700000000000,
  finishedAt: 1700000005000,
  recoveredAt: null,
}

const workingV2: ApplicationDeployment = {
  ...workingV1,
  id: 'dep-2',
  configVersion: 2,
  trigger: 'env_update',
  image: 'ghcr.io/team/app@sha256:2222222222222222222222222222222222222222222222222222222222222222',
  imageDigest: 'sha256:2222222222222222222222222222222222222222222222222222222222222222',
  isLastWorking: true,
  environmentVariables: [{ name: 'LOG_LEVEL', value: 'debug' }],
  createdAt: 1700000010000,
  finishedAt: 1700000015000,
}

const failedV3: ApplicationDeployment = {
  ...workingV2,
  id: 'dep-3',
  configVersion: 3,
  trigger: 'image_update',
  image: 'ghcr.io/team/app@sha256:3333333333333333333333333333333333333333333333333333333333333333',
  imageDigest: 'sha256:3333333333333333333333333333333333333333333333333333333333333333',
  gitCommit: null,
  gitRef: null,
  gitBuildId: null,
  status: 'failed',
  isLastWorking: false,
  failureReason: 'Container exited with code 1 during startup',
  recoveryStatus: 'succeeded',
  recoveryTargetDeploymentId: 'dep-2',
  recoveryTargetConfigVersion: 2,
  recoveryMessage: 'Restored previous working version v2.',
  createdAt: 1700000020000,
  finishedAt: 1700000025000,
  recoveredAt: 1700000030000,
}

const sampleHistory: ApplicationDeploymentHistory = {
  latestDeployment: failedV3,
  lastWorkingDeployment: workingV2,
  deployments: [failedV3, workingV2, workingV1],
}

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})

afterEach(() => vi.unstubAllGlobals())

it('distinguishes failed recovered attempts from the last working version and shows digests, commits, and secret metadata', async () => {
  fetchMock.mockResolvedValueOnce(Response.json(sampleHistory))

  const wrapper = mount(ApplicationDeployments, {
    props: { swarmId: 'swarm-1', application: baseApp },
  })
  await flushPromises()

  expect(wrapper.text()).toContain('Last working: v2')
  expect(wrapper.get('[role="alert"]').text()).toContain('Latest attempt v3 failed')
  expect(wrapper.get('[role="alert"]').text()).toContain('automatically restored working version v2')
  expect(wrapper.get('[role="alert"]').text()).toContain('Container exited with code 1 during startup')

  const listText = wrapper.get('ul[aria-label="Deployment history"]').text()
  expect(listText).toContain('v3')
  expect(listText).toContain('v2')
  expect(listText).toContain('v1')
  expect(listText).toContain('Last working')
  expect(listText).toContain('sha256:111111111111')
  expect(listText).toContain('abcdef1')
  expect(listText).toContain('Restored v2')

  // Failed v3 must NOT have a Redeploy button; successful v2 and v1 MUST have Redeploy buttons.
  const buttonTexts = wrapper.findAll('button').map(b => b.text())
  expect(buttonTexts).not.toContain('Redeploy v3')
  expect(buttonTexts).toContain('Redeploy v2')
  expect(buttonTexts).toContain('Redeploy v1')

  // Expand v1 details to inspect env vars and secret references (values never stored).
  const detailButtons = wrapper.findAll('button').filter(b => b.text().includes('Details'))
  await detailButtons[2]!.trigger('click')
  expect(wrapper.text()).toContain('LOG_LEVEL=info')
  expect(wrapper.text()).toContain('db_password (v1) → /run/secrets/db_password')
  expect(wrapper.text()).toContain('values are never stored')
})

it('redeploys a previous successful version after confirmation and emits redeployed', async () => {
  const redeployedV4: ApplicationDeployment = {
    ...workingV1,
    id: 'dep-4',
    configVersion: 4,
    trigger: 'redeploy',
    sourceDeploymentId: 'dep-1',
    sourceConfigVersion: 1,
    status: 'deploying',
    isLastWorking: false,
    createdAt: 1700000040000,
    finishedAt: null,
  }

  fetchMock
    .mockResolvedValueOnce(Response.json(sampleHistory))
    .mockResolvedValueOnce(Response.json({ deployment: redeployedV4, warnings: null }))
    .mockResolvedValueOnce(Response.json({
      latestDeployment: redeployedV4,
      lastWorkingDeployment: workingV2,
      deployments: [redeployedV4, failedV3, workingV2, workingV1],
    }))

  const wrapper = mount(ApplicationDeployments, {
    props: { swarmId: 'swarm-1', application: baseApp },
  })
  await flushPromises()

  const redeployV1Btn = wrapper.findAll('button').find(b => b.text().includes('Redeploy v1'))!
  await redeployV1Btn.trigger('click')
  expect(wrapper.text()).toContain('leaving volume contents intact')

  const confirmBtn = wrapper.findAll('button').find(b => b.text().includes('Confirm redeploy v1'))!
  await confirmBtn.trigger('click')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/docker/service/svc-1/deployments/dep-1/redeploy?swarmId=swarm-1&version=5',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ keepCurrentSecrets: false }),
    }),
  )
  expect(wrapper.text()).toContain('Started deployment v4 from working version v1.')
  expect(wrapper.emitted('redeployed')).toHaveLength(1)
})

it('offers keep-current-secrets fallback when a historical secret was deleted from Docker Swarm', async () => {
  const redeployedV4: ApplicationDeployment = {
    ...workingV1,
    id: 'dep-4',
    configVersion: 4,
    trigger: 'redeploy',
    sourceDeploymentId: 'dep-1',
    sourceConfigVersion: 1,
    status: 'deploying',
    isLastWorking: false,
    createdAt: 1700000040000,
    finishedAt: null,
  }

  fetchMock
    .mockResolvedValueOnce(Response.json(sampleHistory))
    .mockResolvedValueOnce(Response.json(
      { detail: "Secret 'db_password' (v1) is no longer in Docker Swarm and its value is not stored by UnHost. Re-add the secret or redeploy with current secrets." },
      { status: 409 },
    ))
    .mockResolvedValueOnce(Response.json({ deployment: redeployedV4, warnings: ['Retained currently attached secrets.'] }))
    .mockResolvedValueOnce(Response.json({
      latestDeployment: redeployedV4,
      lastWorkingDeployment: workingV2,
      deployments: [redeployedV4, failedV3, workingV2, workingV1],
    }))

  const wrapper = mount(ApplicationDeployments, {
    props: { swarmId: 'swarm-1', application: baseApp },
  })
  await flushPromises()

  await wrapper.findAll('button').find(b => b.text().includes('Redeploy v1'))!.trigger('click')
  await wrapper.findAll('button').find(b => b.text().includes('Confirm redeploy v1'))!.trigger('click')
  await flushPromises()

  expect(wrapper.text()).toContain("Secret 'db_password' (v1) is no longer in Docker Swarm")
  const keepBtn = wrapper.findAll('button').find(b => b.text().includes('Redeploy keeping current secrets'))!
  await keepBtn.trigger('click')
  await flushPromises()

  expect(fetchMock).toHaveBeenCalledWith(
    '/api/docker/service/svc-1/deployments/dep-1/redeploy?swarmId=swarm-1&version=5',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({ keepCurrentSecrets: true }),
    }),
  )
  expect(wrapper.text()).toContain('Retained currently attached secrets.')
})

it('displays GitHub push webhook trigger and pre-deploy build failure in deployment history', async () => {
  const pushFailed: ApplicationDeployment = {
    ...workingV1,
    id: 'dep-gh-1',
    configVersion: 5,
    trigger: 'github_push',
    image: null,
    imageDigest: null,
    gitCommit: 'deadbeef1234567890abcdef1234567890abcdef',
    gitRef: 'main',
    gitBuildId: 'build-gh-1',
    status: 'failed',
    isLastWorking: false,
    failureReason: 'Build failed during build: Dockerfile syntax error',
    recoveryStatus: 'none',
    recoveryMessage: 'Build failed before modifying the running service.',
    notes: 'GitHub push to main by octocat (deadbee, delivery del-1)',
    createdAt: 1700000050000,
    finishedAt: 1700000055000,
  }

  fetchMock.mockResolvedValueOnce(Response.json({
    latestDeployment: pushFailed,
    lastWorkingDeployment: workingV2,
    deployments: [pushFailed, workingV2],
  }))

  const wrapper = mount(ApplicationDeployments, {
    props: { swarmId: 'swarm-1', application: baseApp },
  })
  await flushPromises()

  const text = wrapper.text()
  expect(text).toContain('GitHub push')
  expect(text).toContain('deadbee')
  expect(text).toContain('Dockerfile syntax error')
  expect(text).toContain('GitHub push to main by octocat')
})
