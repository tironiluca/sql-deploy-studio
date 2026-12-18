import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const migrations = Array.from({ length: 24 }, (_, i) => ({
  file: `${String(i + 1).padStart(4, '0')}_migration.sql`, version: String(i + 1).padStart(4, '0'),
  topic: 'ERP_OUT', releaseVersion: '1', step: i + 1, hasDown: true,
}))
const warning = { severity: 'Warning', code: 'LOCK', message: 'This statement may hold a lock.', line: 12 }

async function setup(page: Page) {
  const writes: any[] = []
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json: [{ id: 'dev', name: 'Development', tags: [] }] })
    if (path === '/api/migrations') return route.fulfill({ json: migrations })
    if (path === '/api/migrations/lint') return route.fulfill({ json: [] })
    if (path === '/api/releases') return route.fulfill({ json: [{ id: 'release-1', name: 'October release', sha256: 'abcdef123456' }] })
    if (path === '/api/releases/release-1') return route.fulfill({ json: { document: {
      selectedVersions: ['0001'], parameters: [{ name: 'id', type: 'Int', required: true }],
      migrations: [
        { migration: { version: '0001', fileName: '0001_frozen.sql' }, findings: [warning] },
        { migration: { version: 'unselected', fileName: 'unselected.sql' }, findings: [{ ...warning, severity: 'High' }] },
      ],
    } } })
    if (path === '/api/deployments' && route.request().method() === 'POST') {
      writes.push(route.request().postDataJSON())
      return route.fulfill({ json: { deploymentId: 'run', status: 'PendingApproval' } })
    }
    if (path === '/api/deployments/run') return route.fulfill({ json: { id: 'run', mode: 'Apply', status: 'PendingApproval', targets: [], logs: [], versions: ['0001'] } })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page)
  await page.goto('/#deploy')
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  return writes
}

test('checks become a separate step, cannot be skipped, and disappear when the risky selection is removed', async ({ page }) => {
  const writes = await setup(page)
  let finishChecks!: () => void
  const pending = new Promise<void>(resolve => { finishChecks = resolve })
  await page.route('**/api/migrations/lint?**', async route => {
    await pending
    const selected = new URL(route.request().url()).searchParams.getAll('versions')
    return route.fulfill({ json: selected.includes('0001') ? [{ version: '0001', file: migrations[0].file, findings: [warning] }] : [] })
  })
  await page.getByRole('checkbox', { name: /0001_migration/ }).check()
  await expect(page.getByRole('button', { name: 'Next: Connections', exact: true })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Step 3: Connections', exact: true })).toBeDisabled()
  finishChecks()
  await page.getByRole('button', { name: 'Next: Checks', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Review migration checks' })).toBeFocused()
  await expect(page.getByRole('checkbox', { name: /0001_migration/ })).toHaveCount(0)
  await page.getByRole('region', { name: 'Migration checks', exact: true }).getByText('0001_migration.sql', { exact: true }).click()
  await expect(page.getByText(warning.message, { exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: 'Development', exact: true }).check()
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeEnabled()
  await page.getByRole('button', { name: 'Step 2: Migrations', exact: true }).click()
  await expect(page.getByRole('checkbox', { name: /0001_migration/ })).toBeChecked()
  await page.getByRole('checkbox', { name: /0001_migration/ }).uncheck()
  await expect(page.getByRole('button', { name: /Step \d+: Checks/ })).toHaveCount(0)
  await page.getByRole('checkbox', { name: /0002_migration/ }).check()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('button', { name: 'Request approval', exact: true }).click()
  expect(writes[0]).toMatchObject({ versions: ['0002'], targetIds: ['dev'] })
})

test('the release step retains parameters and reviews only selected frozen findings', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1100, height: 840 })
  const writes = await setup(page)
  await page.getByRole('checkbox', { name: /0002_migration/ }).check()
  await page.getByRole('radio', { name: 'Immutable release', exact: true }).check()
  await expect(page.getByRole('button', { name: 'Next: Release', exact: true })).toBeEnabled()
  await expect(page.getByRole('checkbox', { name: /0002_migration/ })).toHaveCount(0)
  await page.getByRole('button', { name: 'Next: Release', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Choose an immutable release' })).toBeFocused()
  await page.getByRole('combobox', { name: 'Immutable release', exact: true }).selectOption('release-1')
  await page.getByLabel('Release parameter id', { exact: true }).fill('42')
  await expect(page.getByRole('button', { name: 'Step 5: Connections', exact: true })).toBeDisabled()
  await page.getByRole('button', { name: 'Next: Checks', exact: true }).click()
  await expect(page.getByRole('region', { name: 'Migration checks', exact: true })).toContainText('0001_frozen.sql')
  await expect(page.getByRole('region', { name: 'Migration checks', exact: true })).not.toContainText('unselected.sql')
  await page.getByRole('button', { name: 'Back', exact: true }).click()
  await expect(page.getByLabel('Release parameter id', { exact: true })).toHaveValue('42')
  await page.getByRole('button', { name: 'Step 1: Operation', exact: true }).click()
  await page.getByRole('radio', { name: /Roll back migrations/ }).check()
  await page.getByRole('radio', { name: /Apply migrations/ }).check()
  await page.getByRole('button', { name: 'Step 3: Release', exact: true }).click()
  await expect(page.getByRole('combobox', { name: 'Immutable release', exact: true })).toHaveValue('release-1')
  await expect(page.getByLabel('Release parameter id', { exact: true })).toHaveValue('42')
  await page.screenshot({ path: testInfo.outputPath('release-step.png') })
  await page.getByRole('button', { name: 'Next: Checks', exact: true }).click()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: 'Development', exact: true }).check()
  await page.getByRole('button', { name: 'Request approval', exact: true }).click()
  expect(writes[0]).toMatchObject({ releaseId: 'release-1', parameters: { id: '42' }, versions: ['0001'] })
})

for (const viewport of [{ width: 1366, height: 768 }, { width: 916, height: 840 }, { width: 390, height: 600 }]) {
  test(`steps and actions stay visible while scrolling migrations and checks at ${viewport.width}×${viewport.height}`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport)
    await setup(page)
    await page.route('**/api/migrations/lint?**', route => route.fulfill({ json: [{
      version: '0001', file: migrations[0].file,
      findings: Array.from({ length: 40 }, (_, i) => ({ ...warning, severity: 'High', line: i + 1 })),
    }] }))
    const stepper = page.getByRole('navigation', { name: 'Deployment steps' })
    const next = page.getByRole('button', { name: 'Next: Connections', exact: true })
    const before = await stepper.boundingBox()
    await page.getByRole('checkbox', { name: /0024_migration/ }).scrollIntoViewIfNeeded()
    await expect(stepper).toBeInViewport({ ratio: 1 })
    await expect(next).toBeInViewport({ ratio: 1 })
    expect((await stepper.boundingBox())?.y).toBe(before?.y)
    await page.getByRole('checkbox', { name: /0001_migration/ }).check()
    await page.screenshot({ path: testInfo.outputPath('migration-step.png') })
    await page.getByRole('button', { name: 'Next: Checks', exact: true }).click()
    const content = page.locator('.deploy-step-content')
    await content.evaluate(element => { element.scrollTop = element.scrollHeight })
    await expect(stepper).toBeInViewport({ ratio: 1 })
    await expect(page.getByRole('button', { name: 'Next: Connections', exact: true })).toBeInViewport({ ratio: 1 })
    await page.screenshot({ path: testInfo.outputPath('checks-step.png') })
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(viewport.width)
    expect(await page.locator('.deploy-page').evaluate(element => element.scrollHeight - element.clientHeight)).toBeLessThanOrEqual(1)
  })
}

test('unavailable advisory checks allow the short path to continue', async ({ page }) => {
  await setup(page)
  await page.route('**/api/migrations/lint?**', route => route.fulfill({ status: 503, json: { message: 'Unavailable' } }))
  await page.getByRole('checkbox', { name: /0001_migration/ }).check()
  await expect(page.getByText('Migration checks are unavailable. You can continue and review the SQL before approval.', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: 'Development', exact: true }).check()
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeEnabled()
})
