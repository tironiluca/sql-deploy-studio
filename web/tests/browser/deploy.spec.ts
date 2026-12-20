import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

const targets = [
  { id: 'dev', name: 'Development', tags: ['DEV'], connectionStringMasked: '********' },
  { id: 'qa', name: 'Quality assurance', tags: ['QA'], connectionStringMasked: '********' },
  { id: 'reporting', name: 'Reporting warehouse', engine: 'mysql', tags: [], connectionStringMasked: '********' },
]
const migrations = [
  { file: '0001_create_users.sql', version: '0001', hasDown: true, modifiedAt: '2026-10-01T12:00:00Z' },
  { file: '0002_add_email.sql', version: '0002', hasDown: false, modifiedAt: '2026-10-02T12:00:00Z' },
]

async function setup(page: Page) {
  const writes: any[] = []
  const state = { status: 'PendingApproval', reads: 0, logs: [] as any[], targets: [] as any[] }
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json: targets })
    if (path === '/api/migrations') return route.fulfill({ json: migrations })
    if (path === '/api/deployments' && route.request().method() === 'POST') {
      writes.push(route.request().postDataJSON())
      return route.fulfill({ json: { deploymentId: 'request-1', status: state.status } })
    }
    if (path === '/api/deployments/request-1') {
      state.reads++
      return route.fulfill({ json: { id: 'request-1', mode: writes.at(-1)?.mode ?? 'Apply', status: state.status, requestedBy: 'Tester', createdAt: '2026-10-06T12:00:00Z', versions: ['0001'], targets: state.targets, logs: state.logs } })
    }
    if (path === '/api/deployments') return route.fulfill({ json: [] })
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: false } })
    if (path.endsWith('/reviews')) return route.fulfill({ json: { items: [] } })
    return route.fulfill({ json: {} })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await expect(page.getByRole('main')).toBeVisible()
  const menu = page.getByRole('button', { name: 'Open navigation' })
  if (await menu.isVisible()) await menu.click()
  await page.getByRole('button', { name: 'Deploy', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Choose an operation' })).toBeVisible()
  return { writes, state }
}

async function selectInputs(page: Page) {
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: /Development/ }).check()
  await expect(page.getByRole('checkbox', { name: /Reporting warehouse MySQL/ })).toBeVisible()
}

test('offers native deployment targets and prevents mixed-engine requests', async ({ page }) => {
  const { writes } = await setup(page)
  await selectInputs(page)
  const mysql = page.getByRole('checkbox', { name: /Reporting warehouse MySQL/ })
  await mysql.check()
  const submit = page.getByRole('button', { name: 'Request approval', exact: true })
  await expect(page.getByText('Choose connections for a single database engine.')).toBeVisible()
  await expect(submit).toBeDisabled()
  await page.getByRole('checkbox', { name: /Development/ }).uncheck()
  await expect(submit).toBeEnabled()
  await submit.click()
  await expect(page.getByRole('status')).toHaveText('Awaiting approval')
  expect(writes).toEqual([{ mode: 'Apply', targetIds: ['reporting'], versions: ['0001'], toVersion: '' }])
})

test('requests only the selected second script when the first script is unchecked', async ({ page }) => {
  const { writes } = await setup(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await page.getByRole('checkbox', { name: /0002_add_email/ }).check()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).uncheck()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: /Development/ }).check()
  await page.getByRole('button', { name: 'Request approval', exact: true }).click()
  await expect(page.getByRole('status')).toHaveText('Awaiting approval')
  expect(writes).toEqual([{ mode: 'Apply', targetIds: ['dev'], versions: ['0002'], toVersion: '' }])
})

test('reviews selections, preserves hidden selections and sends an approval request', async ({ page }, testInfo) => {
  const { writes } = await setup(page)
  const submit = page.getByRole('button', { name: 'Request approval', exact: true })
  await expect(submit).toBeDisabled()
  await selectInputs(page)
  await expect(submit).toBeEnabled()
  await page.getByLabel('Search connections').fill(' quality ')
  await expect(page.getByRole('checkbox', { name: /Quality assurance/ })).toBeVisible()
  await expect(page.getByRole('checkbox', { name: /Development/ })).toHaveCount(0)
  await expect(page.getByText('1 selected connection is hidden by this search.')).toBeVisible()
  await page.getByRole('region', { name: /Choose connections/ }).getByRole('button', { name: 'Select filtered (1)' }).click()
  const review = page.getByRole('region', { name: 'Review deployment' })
  await expect(review).toContainText('2 selected')
  await expect(review).toContainText('Versions: 0001')
  await expect(review).toContainText('Development')
  await page.screenshot({ path: testInfo.outputPath('deploy-desktop.png'), fullPage: true })
  await submit.click()
  await expect(page.getByRole('status')).toHaveText('Awaiting approval')
  expect(writes).toEqual([{ mode: 'Apply', targetIds: ['dev', 'qa'], versions: ['0001'], toVersion: '' }])
  await expect(submit).toBeDisabled()
  await expect(page.getByLabel('Deployment logs')).toContainText('Logs will appear after approval.')
  await page.getByRole('button', { name: 'Open Approvals' }).click()
  await expect(page.getByRole('heading', { name: 'Pending Approvals',exact:true })).toBeVisible()
  await page.getByRole('button', { name: 'Deploy', exact: true }).click()
  await expect(page.getByRole('status')).toHaveText('Awaiting approval')
  await expect(review).toContainText('2 selected')
})

test('rollback requires a nonblank version and never sends migration selections', async ({ page }) => {
  const { writes } = await setup(page)
  await selectInputs(page)
  await page.getByRole('button', { name: 'Step 1: Operation', exact: true }).click()
  await page.getByRole('radio', { name: /Roll back migrations/ }).check()
  await page.getByRole('button', { name: 'Next: Rollback version', exact: true }).click()
  const submit = page.getByRole('button', { name: 'Request approval', exact: true })
  await expect(submit).toBeDisabled()
  await page.getByLabel('Keep migrations up to version').fill('  ')
  await expect(submit).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Next: Connections', exact: true })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Step 3: Connections', exact: true })).toBeDisabled()
  await page.getByLabel('Keep migrations up to version').fill(' 0001 ')
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await submit.click()
  await expect(page.getByRole('status')).toHaveText('Awaiting approval')
  expect(writes[0]).toEqual({ mode: 'Rollback', targetIds: ['dev'], versions: [], toVersion: '0001' })
})

test('shows creation errors without losing input or reporting success', async ({ page }) => {
  const { writes } = await setup(page)
  await selectInputs(page)
  await page.route('**/api/deployments', route => route.fulfill({ status: 403, json: { message: 'You do not have permission to deploy.' } }))
  await page.getByRole('button', { name: 'Request approval', exact: true }).click()
  await expect(page.getByRole('alert')).toHaveText('You do not have permission to deploy.')
  await expect(page.locator('.migration-option input').first()).toBeChecked()
  await expect(page.getByRole('checkbox', { name: /Development/ })).toBeChecked()
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeEnabled()
  await expect(page.getByRole('status')).toHaveCount(0)
  expect(writes).toHaveLength(0)
})

test('prevents duplicate submissions while a request is in flight', async ({ page }) => {
  const { writes } = await setup(page)
  await selectInputs(page)
  let release!: () => void
  const pending = new Promise<void>(resolve => { release = resolve })
  let requests = 0
  await page.route('**/api/deployments', async route => {
    requests++
    await pending
    return route.fulfill({ json: { deploymentId: 'request-1', status: 'PendingApproval' } })
  })
  await page.getByRole('button', { name: 'Request approval', exact: true }).click()
  await expect(page.getByRole('button', { name: 'Submitting…' })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Step 1: Operation', exact: true })).toBeDisabled()
  expect(requests).toBe(1)
  release()
  await expect(page.getByRole('status')).toHaveText('Awaiting approval')
  expect(writes).toHaveLength(0)
})

test('recovers monitoring errors and follows pending approval through completion', async ({ page }) => {
  const { state } = await setup(page)
  await selectInputs(page)
  let failing = true
  await page.route('**/api/deployments/request-1', async (route) => {
    if (failing) return route.fulfill({ status: 503, json: { message: 'Temporarily unavailable.' } })
    await route.fallback()
  })
  await page.getByRole('button', { name: 'Request approval', exact: true }).click()
  await expect(page.getByRole('alert')).toContainText('Retrying automatically.')
  failing = false
  await expect(page.getByRole('alert')).toHaveCount(0, { timeout: 7000 })
  state.status = 'Succeeded'
  state.targets = [{ targetId: 'dev', targetName: 'Development', status: 'Succeeded' }]
  state.logs = [{ targetId: 'dev', targetName: 'Development', level: 'success', message: 'Done.', timestamp: '2026-10-06T12:00:00Z' }]
  await expect(page.getByRole('status')).toHaveText('Succeeded', { timeout: 7000 })
  await expect(page.getByLabel('Deployment logs')).toContainText('[Development] [success] Done.')
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeEnabled()
  await page.getByRole('button', { name: 'View in History' }).click()
  await expect(page.getByRole('heading', { name: 'Deployment History' })).toBeVisible()
  const execution = page.getByRole('region', { name: 'Deployment execution' })
  await expect(execution.getByRole('heading', { name: 'Apply — Succeeded' })).toBeVisible()
  await expect(execution.getByRole('tabpanel', { name: 'Connections' })).toContainText('Development')
})

test('dry runs include initial persisted logs and clear stale rollback input', async ({ page }) => {
  const { writes, state } = await setup(page)
  await selectInputs(page)
  await page.getByRole('button', { name: 'Step 1: Operation', exact: true }).click()
  await page.getByRole('radio', { name: /Roll back migrations/ }).check()
  await page.getByRole('button', { name: 'Next: Rollback version', exact: true }).click()
  await page.getByLabel('Keep migrations up to version').fill('0000')
  await page.getByRole('button', { name: 'Step 1: Operation', exact: true }).click()
  await page.getByRole('radio', { name: /Check SQL compilation/ }).check()
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  state.status = 'Succeeded'
  state.logs = [{ targetId: 'dev', targetName: 'Development', level: 'info', message: 'Compilation complete.', timestamp: '2026-10-06T12:00:00Z' }]
  await page.getByRole('button', { name: 'Start dry run' }).click()
  await expect(page.getByLabel('Deployment logs')).toContainText('Compilation complete.')
  expect(writes[0]).toEqual({ mode: 'DryRunCompile', targetIds: ['dev'], versions: ['0001'], toVersion: '' })
})

test('failed lists can be retried and empty search has clear feedback', async ({ page }) => {
  await setup(page)
  await page.route('**/api/migrations', route => route.fulfill({ status: 500, json: { message: 'Cannot read migrations.' } }))
  // Remount the picker to exercise its error state.
  await page.getByRole('radio', { name: /Roll back migrations/ }).check()
  await page.getByRole('radio', { name: /Apply migrations/ }).check()
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await expect(page.getByRole('alert')).toHaveText('Cannot read migrations.')
  await page.route('**/api/migrations', route => route.fulfill({ json: migrations }))
  await page.getByRole('button', { name: 'Retry migrations' }).click()
  await expect(page.getByRole('checkbox', { name: /0001_create_users/ })).toBeVisible()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByLabel('Search connections').fill('missing')
  await expect(page.getByText('No connections match your search.')).toBeVisible()
})

test('new uploads are selected and the layout fits a narrow screen', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 390, height: 844 })
  await setup(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByText('Upload or paste a SQL migration', { exact: true }).click()
  await page.route('**/api/migrations/upload', route => route.fulfill({ json: { file: '0003_new.sql', version: '0003' } }))
  await page.route('**/api/migrations', route => route.fulfill({ json: [...migrations, { file: '0003_new.sql', version: '0003', hasDown: true, modifiedAt: '2026-10-06T12:00:00Z' }] }))
  await page.locator('.deploy-page input[type=file]').setInputFiles({ name: '0003_new.sql', mimeType: 'application/sql', buffer: Buffer.from('-- +migrate Up\nSELECT 1;\n-- +migrate Down\nSELECT 1;') })
  await page.getByRole('button', { name: 'Upload migration', exact: true }).click()
  await expect(page.getByRole('checkbox', { name: /0003_new/ })).toBeChecked()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await expect(page.getByRole('region', { name: 'Review deployment' })).toContainText('Versions: 0003')
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('deploy-mobile.png'), fullPage: true })
})

test('pasted SQL keeps GO batches and rollback markers, saves and selects the migration', async ({ page, context }, testInfo) => {
  await page.setViewportSize({ width: 390, height: 844 })
  const { writes } = await setup(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await page.getByText('Upload or paste a SQL migration', { exact: true }).click()
  await page.getByRole('radio', { name: 'Paste SQL', exact: true }).check()
  await expect(page.getByLabel('Migration file name')).toHaveValue(/^\d+_pasted_migration\.sql$/)
  const save = page.getByRole('button', { name: 'Save migration', exact: true })
  await expect(save).toBeDisabled()
  await context.grantPermissions(['clipboard-read', 'clipboard-write'])
  const script = "-- +migrate Up\nSET QUOTED_IDENTIFIER ON;\nGO\nCREATE OR ALTER PROCEDURE dbo.Pasted AS SELECT N'caffè';\nGO\n-- +migrate Down\nDROP PROCEDURE dbo.Pasted;\nGO\n"
  await page.evaluate(text => navigator.clipboard.writeText(text), script)
  await page.getByRole('button', { name: 'Paste from clipboard' }).click()
  await expect(page.getByLabel('SQL script', { exact: true })).toHaveValue(script)
  // The user can review and edit clipboard text before saving it.
  const edited = script.replace("N'caffè'", "N'caffè reviewed'")
  await page.getByLabel('SQL script', { exact: true }).fill(edited)
  await page.getByLabel('Migration file name').fill('0003_pasted.sql')
  let upload = ''
  await page.route('**/api/migrations/upload', route => {
    upload = route.request().postDataBuffer()!.toString('utf8')
    return route.fulfill({ json: { file: '0003_pasted.sql', version: '0003' } })
  })
  await page.route('**/api/migrations', route => route.fulfill({ json: [...migrations, { file: '0003_pasted.sql', version: '0003', hasDown: true, modifiedAt: '2026-10-06T12:00:00Z' }] }))
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('deploy-paste-mobile.png'), fullPage: true })
  await save.click()
  await expect(page.getByRole('checkbox', { name: /0003_pasted/ })).toBeChecked()
  await expect(page.getByRole('checkbox', { name: /0001_create_users/ })).toBeChecked()
  expect(upload).toContain('name="file"; filename="0003_pasted.sql"')
  expect(upload).toContain(edited)
  await expect(page.getByLabel('SQL script', { exact: true })).toHaveValue('')
  await expect(save).toBeDisabled()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: /Development/ }).check()
  await page.getByRole('button', { name: 'Request approval', exact: true }).click()
  expect(writes[0].versions).toEqual(['0001', '0003'])
})

test('Adapt for deployment rewrites pasted SQL in place, explains the changes and never saves', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 390, height: 844 })
  await setup(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByText('Upload or paste a SQL migration', { exact: true }).click()
  await page.getByRole('radio', { name: 'Paste SQL', exact: true }).check()
  const adaptButton = page.getByRole('button', { name: 'Adapt for deployment', exact: true })
  await expect(adaptButton).toBeDisabled()
  const editor = page.getByLabel('SQL script', { exact: true })
  const original = 'USE [Shop];\nBEGIN TRAN;\nSELECT 1;\nCOMMIT;'
  const adapted = '/* adapted: removed USE [Shop] */\n/* adapted: removed BEGIN TRAN */\nSELECT 1;\n/* adapted: removed COMMIT */'
  await editor.fill(original)
  await page.getByLabel('Migration file name').fill('0003_wrapped.sql')
  let request: any
  let uploads = 0
  await page.route('**/api/migrations/upload', route => { uploads++; return route.fulfill({ json: { file: '0003_wrapped.sql', version: '0003' } }) })
  await page.route('**/api/migrations/adapt', route => {
    request = route.request().postDataJSON()
    return route.fulfill({ json: { sql: adapted, mode: 'Atomic', deployable: true, changed: true, warnings: [], changes: ['Up: removed USE [Shop]; the script runs in the database of each selected target.', 'Up: removed the outer BEGIN TRANSACTION and COMMIT; the runner commits the script and its history row together.'] } })
  })
  await adaptButton.click()
  await expect(editor).toHaveValue(adapted)
  expect(request).toEqual({ content: original, fileName: '0003_wrapped.sql' })
  const result = page.getByRole('status').filter({ hasText: 'Adapted for Atomic transaction mode' })
  await expect(result).toContainText('removed the outer BEGIN TRANSACTION and COMMIT')
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('deploy-adapt-mobile.png'), fullPage: true })
  expect(uploads).toBe(0)
  await editor.fill(adapted + '\nSELECT 2;')
  await expect(result).toHaveCount(0)
})

test('Adapt for deployment turns a picked file into reviewable pasted SQL and reports External mode and leftovers', async ({ page }) => {
  await setup(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByText('Upload or paste a SQL migration', { exact: true }).click()
  const original = 'BEGIN TRY\nBEGIN TRAN;\nSELECT 1;\nCOMMIT;\nEND TRY\nBEGIN CATCH\nROLLBACK;\nTHROW;\nEND CATCH;\nGO\nUSE other;'
  const adapted = '-- +migrate Transaction External\n' + original
  await page.route('**/api/migrations/adapt', route => {
    expect(route.request().postDataJSON()).toEqual({ content: original, fileName: '0003_existing.sql' })
    return route.fulfill({ json: { sql: adapted, mode: 'External', deployable: false, changed: true,
      changes: ['Declared -- +migrate Transaction External because the Up script controls its own transactions beyond one outer BEGIN/COMMIT pair.'],
      warnings: ['External mode cannot commit the SQL and its history row together.', 'Up script: Migration 0003 changes database context. Use a separate target and migration instead.'] } })
  })
  await page.getByLabel('SQL migration file', { exact: true }).setInputFiles({ name: '0003_existing.sql', mimeType: 'application/sql', buffer: Buffer.from(original) })
  await expect(page.locator('.upload-preview')).toContainText('BEGIN CATCH')
  await page.getByRole('button', { name: 'Adapt for deployment', exact: true }).click()
  await expect(page.getByRole('radio', { name: 'Paste SQL', exact: true })).toBeChecked()
  await expect(page.getByLabel('SQL script', { exact: true })).toHaveValue(adapted)
  await expect(page.getByLabel('Migration file name')).toHaveValue('0003_existing.sql')
  const result = page.getByRole('alert')
  await expect(result).toContainText('The script still cannot be deployed')
  await expect(result).toContainText('changes database context')
  await expect(result).toContainText('Declared -- +migrate Transaction External')
})

test('Adapt for deployment shows the server message and keeps the SQL when it fails or nothing needs changing', async ({ page }) => {
  await setup(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByText('Upload or paste a SQL migration', { exact: true }).click()
  await page.getByRole('radio', { name: 'Paste SQL', exact: true }).check()
  const editor = page.getByLabel('SQL script', { exact: true })
  await editor.fill('SELECT 1;')
  await page.route('**/api/migrations/adapt', route => route.fulfill({ status: 400, json: { message: 'The migration is larger than 10 MB.' } }))
  await page.getByRole('button', { name: 'Adapt for deployment', exact: true }).click()
  await expect(page.getByRole('alert')).toHaveText('The migration is larger than 10 MB.')
  await expect(editor).toHaveValue('SELECT 1;')
  await page.route('**/api/migrations/adapt', route => route.fulfill({ json: { sql: 'SELECT 1;', mode: 'Atomic', deployable: true, changed: false, changes: [], warnings: [] } }))
  await page.getByRole('button', { name: 'Adapt for deployment', exact: true }).click()
  await expect(page.getByRole('status')).toHaveText('No changes needed: the script already meets the deployment rules.')
  await expect(page.getByRole('alert')).toHaveCount(0)
  await expect(editor).toHaveValue('SELECT 1;')
})

for (const clipboard of ['denied', 'unavailable']) {
  test(`SQL can be pasted manually when clipboard access is ${clipboard}, with validation and upload retry`, async ({ page }) => {
    await setup(page)
    await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
    await page.getByText('Upload or paste a SQL migration', { exact: true }).click()
    await page.getByRole('radio', { name: 'Paste SQL', exact: true }).check()
    await page.evaluate(state => Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: state === 'unavailable' ? undefined : { readText: async () => { throw new Error('Permission denied') } },
    }), clipboard)
    await page.getByRole('button', { name: 'Paste from clipboard' }).click()
    await expect(page.getByRole('alert')).toContainText('Paste into the SQL script field with Ctrl+V')
    const editor = page.getByLabel('SQL script', { exact: true })
    await expect(editor).toBeFocused()
    await editor.fill('  \n  ')
    const save = page.getByRole('button', { name: 'Save migration', exact: true })
    await expect(save).toBeDisabled()
    const script = 'SELECT 1;\nGO\nSELECT 2;'
    await editor.fill(script)
    for (const invalid of ['', 'migration.txt', '../0003_change.sql']) {
      await page.getByLabel('Migration file name').fill(invalid)
      await expect(save).toBeDisabled()
    }
    await page.getByLabel('Migration file name').fill('0003_change.sql')
    await page.route('**/api/migrations/upload', route => route.fulfill({ status: 500, body: 'Could not save migration.' }))
    await save.click()
    await expect(page.getByRole('alert')).toHaveText('Could not save migration.')
    await expect(editor).toHaveValue(script)
    await expect(page.getByLabel('Migration file name')).toHaveValue('0003_change.sql')
    await expect(save).toBeEnabled()
    await page.route('**/api/migrations/upload', route => route.fulfill({ json: { file: '0003_change.sql', version: '0003' } }))
    await page.route('**/api/migrations', route => route.fulfill({ json: [...migrations, { file: '0003_change.sql', version: '0003', hasDown: false, modifiedAt: '2026-10-06T12:00:00Z' }] }))
    await save.click()
    await expect(page.getByRole('checkbox', { name: /0003_change/ })).toBeChecked()
    await expect(editor).toHaveValue('')
  })
}

test('an empty clipboard preserves the SQL draft and switching sources preserves the selected file', async ({ page }) => {
  await setup(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByText('Upload or paste a SQL migration', { exact: true }).click()
  await page.getByLabel('SQL migration file', { exact: true }).setInputFiles({ name: '0003_existing.sql', mimeType: 'application/sql', buffer: Buffer.from('SELECT 3;\nGO') })
  await page.getByRole('radio', { name: 'Paste SQL', exact: true }).check()
  await page.getByLabel('SQL script', { exact: true }).fill('SELECT 1;\nGO')
  await page.evaluate(() => Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { readText: async () => '  \n' } }))
  await page.getByRole('button', { name: 'Paste from clipboard' }).click()
  await expect(page.getByRole('alert')).toContainText('The clipboard is empty.')
  await expect(page.getByLabel('SQL script', { exact: true })).toHaveValue('SELECT 1;\nGO')
  await page.getByRole('radio', { name: 'Upload file', exact: true }).check()
  await expect(page.getByLabel('SQL migration file', { exact: true })).toHaveValue(/0003_existing\.sql$/)
  await expect(page.locator('.upload-preview')).toContainText('SELECT 3;')
  await expect(page.getByRole('button', { name: 'Upload migration', exact: true })).toBeEnabled()
})

test('returning to Deploy refreshes connections and migrations while keeping valid selections', async ({ page }) => {
  await setup(page)
  await selectInputs(page)
  await page.getByRole('button', { name: 'Available Connections', exact: true }).click()
  await page.route('**/api/targets', route => route.fulfill({ json: [{ ...targets[0], name: 'Renamed development' }, targets[1]] }))
  await page.route('**/api/migrations', route => route.fulfill({ json: [migrations[1]] }))
  await page.getByRole('button', { name: 'Deploy', exact: true }).click()
  await expect(page.getByRole('checkbox', { name: /Renamed development/ })).toBeChecked()
  await expect(page.getByRole('checkbox', { name: /0001_create_users/ })).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Review deployment' })).toContainText('0 selected')
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeDisabled()
})

test('stepper gates progress, moves focus and retains selections when going back', async ({ page }, testInfo) => {
  await setup(page)
  const operationStep = page.getByRole('button', { name: 'Step 1: Operation', exact: true })
  const connectionStep = page.getByRole('button', { name: 'Step 3: Connections', exact: true })
  await expect(operationStep).toHaveAttribute('aria-current', 'step')
  await expect(page.getByRole('button', { name: 'Back', exact: true })).toBeDisabled()
  await expect(connectionStep).toBeDisabled()
  await expect(page.getByRole('region', { name: 'Choose migrations' })).toHaveCount(0)
  await page.screenshot({ path: testInfo.outputPath('deploy-stepper-operation.png'), fullPage: true })
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Choose migrations' })).toBeFocused()
  await expect(page.getByRole('button', { name: 'Next: Connections', exact: true })).toBeDisabled()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Choose connections' })).toBeFocused()
  await expect(connectionStep).toHaveAttribute('aria-current', 'step')
  await page.getByRole('checkbox', { name: /Development/ }).check()
  await page.getByRole('button', { name: 'Back', exact: true }).click()
  await expect(page.getByRole('checkbox', { name: /0001_create_users/ })).toBeChecked()
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeDisabled()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).uncheck()
  await expect(connectionStep).toBeDisabled()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await connectionStep.click()
  await expect(page.getByRole('checkbox', { name: /Development/ })).toBeChecked()
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeEnabled()
})

async function privateWorkspace(page: Page) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    const scope = route.request().headers()['x-sqldeploy-workspace'] ?? 'user:alice'
    if (path === '/api/workspace/session') return route.fulfill({ json: { userId: 'alice', name: 'Alice', workspaceId: scope, isAdministrator: false, workspaces: [
      { id: 'user:alice', name: 'My workspace', permissions: 'All' },
      { id: 'project:team', name: 'Team', permissions: 'Deploy, Query' },
      { id: 'project:viewers', name: 'Viewers', permissions: 'View' },
    ] } })
    if (path === '/api/targets') return route.fulfill({ json: targets })
    if (path === '/api/migrations') return route.fulfill({ json: migrations })
    if (path.startsWith('/api/account/preferences/')) return route.fulfill({ json: { value: null, revision: null } })
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Alice', canApprove: false } })
    return route.fulfill({ json: [] })
  })
  await page.goto('/#deploy')
  await expect(page.getByRole('heading', { name: 'Choose an operation' })).toBeVisible()
}

test('a private workspace says why Apply cannot be requested and offers a way forward', async ({ page }) => {
  await privateWorkspace(page)
  const notice = page.locator('#deploy-private-workspace')
  await expect(notice).toContainText("You can't submit this from My workspace")
  await expect(notice).toContainText('Apply migrations')
  await expect(page.getByText('Needs a project workspace')).toHaveCount(2)
  await expect(page.getByText('Complete the setup steps to submit your request.')).toHaveCount(0)
  await expect(notice.getByRole('button', { name: 'Switch to Team', exact: true })).toBeVisible()
  await expect(notice.getByRole('button', { name: /Switch to Viewers/ })).toHaveCount(0)

  await selectInputs(page)
  const submit = page.getByRole('button', { name: 'Request approval', exact: true })
  await expect(submit).toBeDisabled()
  await expect(submit).toHaveAccessibleDescription(/You can't submit this from My workspace/)
  await expect(page.getByLabel('Start at (optional)')).toHaveCount(0)
})

test('a private workspace can switch to a dry run, which needs no approval', async ({ page }) => {
  await privateWorkspace(page)
  await page.getByRole('button', { name: 'Switch to a dry run', exact: true }).click()
  await expect(page.locator('#deploy-private-workspace')).toHaveCount(0)
  await expect(page.getByRole('radio', { name: /Test in a transaction/ })).toBeChecked()
  await selectInputs(page)
  await expect(page.getByRole('button', { name: 'Start dry run', exact: true })).toBeEnabled()
})

test('a private workspace can switch to a project workspace to request approval', async ({ page }) => {
  await privateWorkspace(page)
  await page.locator('#deploy-private-workspace').getByRole('button', { name: 'Switch to Team', exact: true }).click()
  await expect(page.getByLabel('Active workspace')).toHaveValue('project:team')
  await expect(page.locator('#deploy-private-workspace')).toHaveCount(0)
  await selectInputs(page)
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeEnabled()
})
