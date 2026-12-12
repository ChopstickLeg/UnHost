import { expect, test } from './fixtures'

test.use({ withDockerEngine: true, trace: 'off', screenshot: 'off' })

test('operator can publish a web application route, inspect status, and remove it while workers stay excluded', async ({
  page,
  installation,
  dockerEngine,
}) => {
  if (!dockerEngine) throw new Error('This test requires an isolated Docker Engine.')
  test.setTimeout(120_000)

  for (let attempt = 0; ; attempt++) {
    try {
      await page.goto('/')
      break
    } catch (error) {
      if (attempt >= 2 || !(error instanceof Error) || !error.message.includes('ERR_NETWORK_CHANGED')) {
        throw error
      }
      await page.waitForTimeout(250)
    }
  }

  await page.getByLabel('Email', { exact: true }).fill('ingress-ui@example.com')
  await page.getByLabel('Password', { exact: true }).fill('Ingress-Ui123!')
  await page.getByLabel('Setup key', { exact: true }).fill(installation.bootstrapSecret)
  await page.getByRole('button', { name: 'Create account' }).click()
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible()
  await page.getByLabel('Email', { exact: true }).fill('ingress-ui@example.com')
  await page.getByLabel('Password', { exact: true }).fill('Ingress-Ui123!')
  await page.getByRole('button', { name: 'Sign in' }).click()

  await expect(page.getByText('Standalone Engine', { exact: true })).toBeVisible()
  await page.getByLabel('Advertised address').fill(dockerEngine.address)
  await page.getByRole('button', { name: 'Initialize Swarm' }).click()

  // Deploy a web application and a worker application from the Applications view.
  const deployForm = page.getByRole('form', { name: 'Deploy application' })
  await page.getByRole('button', { name: 'Deploy application' }).click()
  await deployForm.getByLabel('Name', { exact: true }).fill('hello')
  await deployForm.getByLabel('Public image reference', { exact: true }).fill('caddy:2-alpine')
  await deployForm.getByRole('button', { name: 'Deploy application' }).click()
  await expect(page.getByRole('button', { name: /hello/ })).toBeVisible({ timeout: 30_000 })

  await page.getByRole('button', { name: 'Deploy application' }).click()
  await deployForm.getByLabel('Name', { exact: true }).fill('bgworker')
  await deployForm.getByRole('button', { name: 'worker', exact: true }).click()
  await deployForm.getByLabel('Public image reference', { exact: true }).fill('caddy:2-alpine')
  await deployForm.getByRole('button', { name: 'Deploy application' }).click()
  await expect(page.getByRole('button', { name: /bgworker/ })).toBeVisible({ timeout: 30_000 })

  // Navigate to Public routes: only the web application should appear.
  await page.getByRole('link', { name: 'Public routes' }).click()
  await expect(page.getByRole('heading', { name: 'Public routes' })).toBeVisible()
  await expect(page.getByRole('link', { name: 'hello', exact: true })).toBeVisible()
  await expect(page.getByRole('link', { name: 'bgworker', exact: true })).toHaveCount(0)

  // Publish hello.localhost on port 80 and verify route status details appear.
  await page.getByLabel('Hostname').fill('hello.localhost')
  await page.getByLabel('Internal port').fill('80')
  await page.getByRole('button', { name: 'Create route' }).click()
  await expect(page.getByRole('link', { name: 'hello.localhost' })).toBeVisible({ timeout: 20_000 })
  await expect(page.getByText('DNS records', { exact: true })).toBeVisible()
  await expect(page.getByText('TLS certificate', { exact: true })).toBeVisible()
  await expect(page.getByText('Manager HTTPS probe', { exact: true })).toBeVisible()

  // Remove the route with confirmation.
  await page.getByRole('button', { name: 'Remove route' }).click()
  await page.getByRole('button', { name: 'Confirm removal' }).click()
  await expect(page.getByText('No public hostname', { exact: true })).toBeVisible({ timeout: 20_000 })
})
