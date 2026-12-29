import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/router'
import BackupsPanel from '../BackupsPanel.vue'
import SetupView from '@/views/SetupView.vue'
import type { BackupLocation, BackupSnapshot } from '@/lib/backups'

enableAutoUnmount(afterEach)
const fetchMock = vi.fn<typeof fetch>()

const primaryLocation: BackupLocation = {
  id: 'loc-1',
  name: 'Primary MinIO',
  bucket: 'unhost-backups',
  region: 'us-east-1',
  endpointUrl: 'http://127.0.0.1:9000',
  prefix: 'prod',
  accessKeyId: 'minioadmin',
  forcePathStyle: true,
  createdAt: 1700000000000,
  updatedAt: 1700000000000,
  lastBackupAt: null,
  lastBackupKey: null,
}

const secondaryLocation: BackupLocation = {
  id: 'loc-2',
  name: 'Secondary AWS S3',
  bucket: 'unhost-dr-bucket',
  region: 'eu-west-1',
  endpointUrl: null,
  prefix: null,
  accessKeyId: 'AKIAEXAMPLE',
  forcePathStyle: false,
  createdAt: 1700000001000,
  updatedAt: 1700000001000,
  lastBackupAt: 1700000005000,
  lastBackupKey: 'unhost-backup-20261228-010000Z.uhbk',
}

const snapshot1: BackupSnapshot = {
  key: 'prod/unhost-backup-20261228-010000Z.uhbk',
  fileName: 'unhost-backup-20261228-010000Z.uhbk',
  sizeBytes: 49152,
  lastModifiedUtc: '2026-12-28T01:00:00Z',
}

beforeEach(() => {
  fetchMock.mockReset()
  vi.stubGlobal('fetch', fetchMock)
})
afterEach(() => vi.unstubAllGlobals())

it('tests S3 connection, saves multiple locations, exports an encrypted backup, lists snapshots, and removes a location', async () => {
  const router = createAppRouter(createMemoryHistory())
  fetchMock.mockResolvedValueOnce(Response.json([]))
  const wrapper = mount(BackupsPanel, { global: { plugins: [router] } })
  await flushPromises()

  expect(wrapper.text()).toContain('No S3 backup locations configured yet.')
  await wrapper.findAll('button').find(b => b.text().includes('Add S3 location'))!.trigger('click')

  const form = wrapper.get('form[aria-label="Add S3 backup location"]')
  await form.get('#backup-name').setValue('Primary MinIO')
  await form.get('#backup-bucket').setValue('unhost-backups')
  await form.get('#backup-region').setValue('us-east-1')
  await form.get('#backup-endpoint').setValue('http://127.0.0.1:9000')
  await form.get('#backup-prefix').setValue('prod')
  await form.get('#backup-access-key').setValue('minioadmin')
  await form.get('#backup-secret-key').setValue('super-secret-s3-key')
  await form.get('#backup-path-style').setValue(true)

  // Test connection shows verified message
  fetchMock.mockResolvedValueOnce(
    Response.json({ valid: true, message: "Connected to S3 bucket 'unhost-backups' and verified list, read, and write access." }),
  )
  await form.findAll('button').find(b => b.text().includes('Test connection'))!.trigger('click')
  await flushPromises()
  expect(form.get('[role="status"]').text()).toContain('verified list, read, and write access')
  expect(form.text()).toContain('Add verified location')

  // Save verified location
  fetchMock
    .mockResolvedValueOnce(Response.json(primaryLocation, { status: 201 }))
    .mockResolvedValueOnce(Response.json([primaryLocation, secondaryLocation]))
  await form.trigger('submit')
  await flushPromises()

  expect(wrapper.text()).toContain('Primary MinIO')
  expect(wrapper.text()).toContain('Secondary AWS S3')
  expect(wrapper.text()).not.toContain('super-secret-s3-key')

  // Export backup validates passphrase confirmation before posting
  await wrapper.findAll('button').find(b => b.text().includes('Back up now'))!.trigger('click')
  const exportForm = wrapper.get('form[aria-label="Export encrypted backup"]')
  await exportForm.get('#export-passphrase-loc-1').setValue('correct-horse-battery-staple')
  await exportForm.get('#export-passphrase-confirm-loc-1').setValue('mismatch-passphrase')
  await exportForm.trigger('submit')
  await flushPromises()
  expect(exportForm.get('[role="alert"]').text()).toContain('do not match')

  await exportForm.get('#export-passphrase-confirm-loc-1').setValue('correct-horse-battery-staple')
  fetchMock
    .mockResolvedValueOnce(
      Response.json({
        locationId: 'loc-1',
        locationName: 'Primary MinIO',
        objectKey: snapshot1.key,
        fileName: snapshot1.fileName,
        sizeBytes: snapshot1.sizeBytes,
        createdAtUtc: snapshot1.lastModifiedUtc,
      }),
    )
    .mockResolvedValueOnce(Response.json([{ ...primaryLocation, lastBackupAt: 1700000010000, lastBackupKey: snapshot1.key }, secondaryLocation]))
  await exportForm.trigger('submit')
  await flushPromises()
  expect(wrapper.text()).toContain('Uploaded encrypted backup unhost-backup-20261228-010000Z.uhbk')

  // List snapshots drawer shows the uploaded snapshot and supports authenticated in-place restore
  fetchMock.mockResolvedValueOnce(Response.json([snapshot1]))
  await wrapper.findAll('button').find(b => b.text().includes('Snapshots'))!.trigger('click')
  await flushPromises()
  expect(wrapper.text()).toContain(snapshot1.fileName)

  const restoreForm = wrapper.get('form[aria-label="Restore backup snapshot"]')
  await restoreForm.get('#restore-passphrase-loc-1').setValue('correct-horse-battery-staple')
  fetchMock
    .mockResolvedValueOnce(Response.json({ timestamp: '2026-12-28T01:00:00Z', setupComplete: true, instanceId: 'inst-1' }))
    .mockResolvedValueOnce(
      Response.json(
        {
          status: 'restoring',
          message: 'Backup verified and staged for activation on next startup.',
          restartRequired: false,
          objectKey: snapshot1.key,
          backupCreatedAtUtc: snapshot1.lastModifiedUtc,
        },
        { status: 202 },
      ),
    )
  await restoreForm.trigger('submit')
  await flushPromises()
  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/backups/locations/loc-1/restore',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({
        objectKey: snapshot1.key,
        passphrase: 'correct-horse-battery-staple',
      }),
    }),
  )
  expect(wrapper.text()).toContain('Backup verified and staged')

  // Remove requires confirmation
  await wrapper.findAll('button').find(b => b.text().includes('Remove'))!.trigger('click')
  fetchMock
    .mockResolvedValueOnce(new Response(null, { status: 204 }))
    .mockResolvedValueOnce(Response.json([secondaryLocation]))
  await wrapper.findAll('button').find(b => b.text().includes('Confirm removal'))!.trigger('click')
  await flushPromises()
  expect(wrapper.text()).not.toContain('Primary MinIO')
  expect(wrapper.text()).toContain('Secondary AWS S3')
})

it('supports first-run restore from S3 in SetupView', async () => {
  const router = createAppRouter(createMemoryHistory())
  const wrapper = mount(SetupView, { global: { plugins: [router] } })
  await flushPromises()

  await wrapper.findAll('button').find(b => b.text().includes('Restore from S3 backup'))!.trigger('click')
  expect(wrapper.get('h1').text()).toBe('Restore UnHost from S3')

  const form = wrapper.get('form[aria-label="Restore control plane from S3"]')
  await form.get('#restore-setup-key').setValue('bootstrap-secret')
  await form.get('#restore-bucket').setValue('unhost-backups')
  await form.get('#restore-region').setValue('us-east-1')
  await form.get('#restore-endpoint').setValue('http://127.0.0.1:9000')
  await form.get('#restore-prefix').setValue('prod')
  await form.get('#restore-access-key').setValue('minioadmin')
  await form.get('#restore-secret-key').setValue('miniosecret')
  await form.get('#restore-path-style').setValue(true)

  fetchMock.mockResolvedValueOnce(Response.json([snapshot1]))
  await form.findAll('button').find(b => b.text().includes('Test connection & list backups'))!.trigger('click')
  await flushPromises()

  expect(wrapper.text()).toContain(snapshot1.fileName)

  // Editing an S3 connection field clears stale snapshots before restore can run
  await form.get('#restore-prefix').setValue('staging')
  await flushPromises()
  expect(wrapper.text()).not.toContain(snapshot1.fileName)

  await form.get('#restore-prefix').setValue('prod')
  fetchMock.mockResolvedValueOnce(Response.json([snapshot1]))
  await form.findAll('button').find(b => b.text().includes('Test connection & list backups'))!.trigger('click')
  await flushPromises()
  expect(wrapper.text()).toContain(snapshot1.fileName)

  await form.get('#restore-passphrase').setValue('correct-horse-battery-staple')

  fetchMock.mockResolvedValueOnce(
    Response.json(
      {
        status: 'restoring',
        message: 'Backup verified and staged for activation on next startup.',
        restartRequired: false,
        objectKey: snapshot1.key,
        backupCreatedAtUtc: snapshot1.lastModifiedUtc,
      },
      { status: 202 },
    ),
  )
  await form.trigger('submit')
  await flushPromises()

  expect(fetchMock).toHaveBeenLastCalledWith(
    '/api/backups/restore',
    expect.objectContaining({
      method: 'POST',
      body: JSON.stringify({
        bootstrapSecret: 'bootstrap-secret',
        bucket: 'unhost-backups',
        region: 'us-east-1',
        endpointUrl: 'http://127.0.0.1:9000',
        prefix: 'prod',
        accessKeyId: 'minioadmin',
        secretAccessKey: 'miniosecret',
        forcePathStyle: true,
        objectKey: snapshot1.key,
        passphrase: 'correct-horse-battery-staple',
      }),
    }),
  )
  expect(wrapper.get('[role="status"]').text()).toContain('Backup verified and staged')
})
