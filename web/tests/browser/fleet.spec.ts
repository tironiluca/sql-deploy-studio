import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

const cell = (state: string, by = 'alice') => ({ state, appliedAt: state === 'Pending' ? undefined : '2026-10-01T08:00:00Z', appliedBy: state === 'Pending' ? undefined : by })
const statusReport = {
  generatedAt: '2026-10-15T09:00:00Z',
  migrations: [
    { version: '0001', file: '0001_orders.sql', hasDown: true, duplicate: false, missingFile: false },
    { version: '0002', file: '0002_lines.sql', hasDown: false, duplicate: false, missingFile: false },
    { version: '0009', file: '', hasDown: false, duplicate: false, missingFile: true },
  ],
  targets: [
    { targetId: 'dev', targetName: 'Development', tags: ['DEV'], hasHistoryTable: true, error: null, cells: { '0001': cell('Applied'), '0002': cell('Applied') }, applied: 2, pending: 0, drifted: 0, orphaned: 0 },
    { targetId: 'qa', targetName: 'Quality assurance', tags: ['QA'], hasHistoryTable: true, error: null, cells: { '0001': cell('Applied'), '0002': cell('Pending') }, applied: 1, pending: 1, drifted: 0, orphaned: 0 },
    { targetId: 'prod', targetName: 'Production', tags: ['PROD'], hasHistoryTable: true, error: null, cells: { '0001': cell('Drifted', 'bob'), '0002': cell('Pending'), '0009': cell('Orphaned') }, applied: 0, pending: 1, drifted: 1, orphaned: 1 },
    { targetId: 'dr', targetName: 'Disaster recovery', tags: ['PROD'], hasHistoryTable: false, error: 'Cannot open database "MES" requested by the login.', cells: {}, applied: 0, pending: 0, drifted: 0, orphaned: 0 },
  ],
}
const snapshots = [{ id: 'golden', sourceTargetName: 'Production', environment: 'Prod', description: 'Release 12', objectTypes: ['Table'], objectCount: 40, capturedBy: 'Tester', createdAt: '2026-10-01T12:00:00Z' }]
const driftReport = {
  snapshotId: 'golden', snapshotLabel: 'Production · Prod (Release 12)', objectTypes: ['Table'], baselineObjectCount: 40, generatedAt: '2026-10-15T09:00:00Z',
  targets: [
    { targetId: 'qa', targetName: 'Quality assurance', tags: ['QA'], error: null, identical: 38, different: 1, missing: 1, extra: 1, inSync: false, objectsTruncated: false,
      objects: [{ key: 'Table|dbo|Orders', type: 'Table', status: 'Different' }, { key: 'Table|dbo|Lines', type: 'Table', status: 'Missing' }, { key: 'Table|dbo|Scratch', type: 'Table', status: 'Extra' }] },
    { targetId: 'dev', targetName: 'Development', tags: ['DEV'], error: null, identical: 40, different: 0, missing: 0, extra: 0, inSync: true, objects: [], objectsTruncated: false },
  ],
}

async function setup(page: Page, handlers: Record<string, (body: any) => any> = {}) {
  const requests: { path: string, body: any }[] = []
  await page.route('**/api/**', async route => {
    const request = route.request(); const path = new URL(request.url()).pathname
    const body = request.method() === 'POST' ? request.postDataJSON() : undefined
    requests.push({ path, body })
    if (handlers[path]) { const result = handlers[path](body); if (result) return route.fulfill(result) }
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: true } })
    if (path === '/api/fleet/status') return route.fulfill({ json: statusReport })
    if (path === '/api/schema-snapshots') return route.fulfill({ json: snapshots })
    if (path === '/api/fleet/verify-settings') return route.fulfill({ json: { allowedTags: ['SCRATCH', 'SANDBOX', 'VERIFY'] } })
    if (path === '/api/targets') return route.fulfill({ json: [
      { id: 'prod', name: 'Production', tags: ['PROD'], connectionStringMasked: '********' },
      { id: 'sbx', name: 'Sandbox copy', tags: ['sandbox'], connectionStringMasked: '********' }] })
    if (path === '/api/migrations') return route.fulfill({ json: [
      { file: '0001_orders.sql', version: '0001', hasDown: true, modifiedAt: '2026-10-01T12:00:00Z' },
      { file: '0002_lines.sql', version: '0002', hasDown: false, modifiedAt: '2026-10-02T12:00:00Z' }] })
    if (path === '/api/migrations/lint') return route.fulfill({ json: [] })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'Fleet', exact: true }).click()
  return requests
}

test('the status matrix shows every state with text, summarises the fleet and filters', async ({ page }, testInfo) => {
  await setup(page)
  const matrix = page.getByRole('region', { name: 'Migration status by connection' })
  await expect(matrix).toBeVisible()
  const summary = page.getByRole('list', { name: 'Summary' })
  await expect(summary).toContainText('4 connections')
  await expect(summary).toContainText('1 up to date')
  await expect(summary).toContainText('2 with pending')
  await expect(summary).toContainText('1 with drift')
  await expect(summary).toContainText('1 unreachable')

  const prod = matrix.getByRole('row', { name: /Production/ })
  await expect(prod.getByRole('cell', { name: /Drifted/ })).toBeVisible()
  await expect(prod.getByRole('cell', { name: /Pending/ })).toBeVisible()
  await expect(prod.getByRole('cell', { name: /Orphaned/ })).toHaveCount(0)
  await expect(matrix.getByRole('columnheader', { name: /0009/ })).toHaveCount(0)
  await page.getByRole('checkbox', { name: 'Show orphaned scripts' }).check()
  await expect(prod.getByRole('cell', { name: /Orphaned/ })).toBeVisible()
  await expect(matrix.getByRole('row', { name: /Development/ }).getByRole('cell', { name: /Applied/ })).toHaveCount(2)
  await expect(matrix.getByRole('row', { name: /Disaster recovery/ })).toContainText('Could not read: Cannot open database')
  await expect(matrix.getByRole('columnheader', { name: /0002/ })).toContainText('no Down')
  await expect(matrix.getByRole('columnheader', { name: /0009/ })).toContainText('no file')
  await page.getByRole('checkbox', { name: 'Show orphaned scripts' }).uncheck()
  await expect(matrix.getByRole('columnheader', { name: /0009/ })).toHaveCount(0)
  await expect(matrix.getByRole('row', { name: /Quality assurance/ }).getByRole('cell', { name: /Pending/ })).toHaveAttribute('title', /not applied yet/)
  await page.screenshot({ path: testInfo.outputPath('fleet-status-desktop.png'), fullPage: true })

  await page.getByLabel('Search connections').fill('prod')
  await expect(matrix.getByRole('row', { name: /Production/ })).toBeVisible()
  await expect(matrix.getByRole('row', { name: /Development/ })).toHaveCount(0)
  await page.getByLabel('Search connections').fill('')
  await page.getByRole('checkbox', { name: /Only connections needing attention/ }).check()
  await expect(matrix.getByRole('row', { name: /Development/ })).toHaveCount(0)
  await expect(matrix.getByRole('row', { name: /Quality assurance/ })).toBeVisible()
})

test('stays within a narrow screen by scrolling the matrix, not the page', async ({ page }, testInfo) => {
  await setup(page)
  await expect(page.getByRole('region', { name: 'Migration status by connection' })).toBeVisible()
  await page.setViewportSize({ width: 390, height: 844 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path: testInfo.outputPath('fleet-status-mobile.png'), fullPage: true })
})

test('deploying the pending migrations opens Deploy with them ticked', async ({ page }) => {
  await setup(page)
  await expect(page.getByRole('region', { name: 'Migration status by connection' })).toBeVisible()
  await page.getByRole('button', { name: 'Deploy 1 pending migration…' }).click()
  await expect(page.getByRole('heading', { name: 'Choose migrations' })).toBeVisible()
  await expect(page.getByRole('checkbox', { name: /0002_lines/ })).toBeChecked()
  await expect(page.getByRole('checkbox', { name: /0001_orders/ })).not.toBeChecked()
})

test('a failed read can be retried', async ({ page }) => {
  let failures = 1
  await setup(page, { '/api/fleet/status': () => failures-- > 0 ? { status: 500, json: { message: 'The database is busy.' } } : undefined })
  await expect(page.getByRole('alert')).toContainText('The database is busy.')
  await page.getByRole('button', { name: 'Retry' }).click()
  await expect(page.getByRole('region', { name: 'Migration status by connection' })).toBeVisible()
})

const orphanPreview = { targetId:'prod', targetName:'Production', entries:[
  {version:'0009',revision:'a'.repeat(64),appliedAt:'2026-10-01T08:00:00Z',appliedBy:'alice'},
  {version:'old.sql',revision:'b'.repeat(64),appliedAt:'2026-09-01T08:00:00Z',appliedBy:'bob'},
] }

test('orphan cleanup previews one connection, requires confirmation and deletes only selected entries', async ({ page }, testInfo) => {
  let deleted = false
  const requests = await setup(page, {
    '/api/fleet/orphaned-history/prod': () => ({json:orphanPreview}),
    '/api/fleet/orphaned-history/delete': () => { deleted = true; return {json:{targetId:'prod',deletedVersions:['0009']}} },
    '/api/fleet/status': () => deleted ? {json:{...statusReport,targets:statusReport.targets.map(target => target.targetId === 'prod' ? {...target,orphaned:0,cells:{'0001':cell('Drifted'),'0002':cell('Pending')}} : target)}} : undefined,
  })
  const matrix = page.getByRole('region', {name:'Migration status by connection'})
  await matrix.getByRole('row', {name:/Production/}).getByRole('button', {name:'Clear orphaned history…'}).click()
  const preview = page.getByRole('region', {name:'Clear orphaned history — Production'})
  await expect(preview.getByRole('checkbox', {name:/0009/})).toBeChecked()
  await expect(preview.getByRole('checkbox', {name:/old.sql/})).toBeChecked()
  await expect(preview).toContainText('Application tables, application data, and deployment logs are retained.')
  const confirm = preview.getByRole('button', {name:'Confirm delete history'})
  await expect(confirm).toBeDisabled()
  expect(requests.filter(request => request.path === '/api/fleet/orphaned-history/delete')).toHaveLength(0)
  await preview.getByRole('checkbox', {name:/old.sql/}).uncheck()
  await preview.getByRole('checkbox', {name:/I understand this deletes history/}).check()
  await page.setViewportSize({width:390,height:844})
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({path:testInfo.outputPath('orphaned-history-preview-mobile.png'),fullPage:true})
  await confirm.click()
  await expect(page.getByRole('status')).toContainText('Deleted 1 orphaned history entry from Production.')
  await expect(preview).toHaveCount(0)
  await expect(page.getByRole('button', {name:'Clear orphaned history…'})).toHaveCount(0)
  expect(requests.find(request => request.path === '/api/fleet/orphaned-history/delete')?.body).toEqual({targetId:'prod',entries:[{version:'0009',revision:'a'.repeat(64)}],confirmed:true})
})

test('cancelling an orphan preview never deletes history', async ({ page }) => {
  const requests = await setup(page, {'/api/fleet/orphaned-history/prod':() => ({json:orphanPreview})})
  await page.getByRole('button', {name:'Clear orphaned history…'}).click()
  const preview = page.getByRole('region', {name:'Clear orphaned history — Production'})
  await expect(preview.getByRole('checkbox', {name:/0009/})).toBeVisible()
  await preview.getByRole('button', {name:'Cancel cleanup'}).click()
  await expect(preview).toHaveCount(0)
  expect(requests.filter(request => request.path === '/api/fleet/orphaned-history/delete')).toHaveLength(0)
})

test('a stale cleanup is reported and requires a fresh preview and confirmation', async ({ page }) => {
  let stale = false
  const requests = await setup(page, {
    '/api/fleet/orphaned-history/prod':() => ({json:stale ? {...orphanPreview,entries:[]} : orphanPreview}),
    '/api/fleet/orphaned-history/delete':() => { stale = true; return {status:400,json:{message:'Orphaned history changed or its script was restored. Refresh the preview.'}} },
  })
  await page.getByRole('button', {name:'Clear orphaned history…'}).click()
  const preview = page.getByRole('region', {name:'Clear orphaned history — Production'})
  await preview.getByRole('checkbox', {name:/I understand this deletes history/}).check()
  await preview.getByRole('button', {name:'Confirm delete history'}).click()
  await expect(preview.getByRole('alert')).toContainText('script was restored')
  await expect(preview.getByRole('button', {name:'Confirm delete history'})).toBeDisabled()
  await preview.getByRole('button', {name:'Refresh preview'}).click()
  await expect(preview).toContainText('No orphaned history remains on this connection.')
  expect(requests.filter(request => request.path === '/api/fleet/orphaned-history/delete')).toHaveLength(1)
})

test('query-only roles cannot see the cleanup action', async ({ page }) => {
  await setup(page)
  await page.route('**/api/workspace/session',route => route.fulfill({json:{userId:'test-user',name:'Tester',workspaceId:'project:test-project',isAdministrator:false,workspaces:[{id:'project:test-project',name:'Test project',permissions:'View, Query'}]}}))
  await page.reload()
  await expect(page.getByRole('region', {name:'Migration status by connection'})).toBeVisible()
  await expect(page.getByRole('button', {name:'Clear orphaned history…'})).toHaveCount(0)
})

test('history cleanup remains available when the workspace has no migration files', async ({ page }) => {
  await setup(page, {
    '/api/fleet/status':() => ({json:{...statusReport,migrations:[statusReport.migrations[2]],targets:[{...statusReport.targets[2],pending:0,drifted:0,cells:{'0009':cell('Orphaned')}}]}}),
    '/api/fleet/orphaned-history/prod':() => ({json:{...orphanPreview,entries:[orphanPreview.entries[0]]}}),
  })
  await page.getByRole('button', {name:'Clear orphaned history…'}).click()
  await expect(page.getByRole('region', {name:'Clear orphaned history — Production'}).getByRole('checkbox', {name:/0009/})).toBeVisible()
})

test('drift report compares connections to a baseline snapshot and lists the objects', async ({ page }) => {
  const requests = await setup(page, { '/api/fleet/drift': () => ({ json: driftReport }) })
  await page.getByRole('tab', { name: 'Schema drift' }).click()
  const run = page.getByRole('button', { name: 'Run drift report' })
  await expect(run).toBeDisabled()
  await page.getByLabel('Baseline snapshot').selectOption('golden')
  await page.getByLabel('Only connections tagged').fill('QA, DEV')
  await run.click()
  const table = page.getByRole('region', { name: 'Drift by connection' })
  await expect(table.getByRole('row', { name: /Quality assurance/ })).toContainText('Drifted')
  await expect(table.getByRole('row', { name: /Development/ })).toContainText('In sync')
  await table.getByRole('row', { name: /Quality assurance/ }).getByText('3 objects').click()
  await expect(table.locator('.fleet-chip.Missing')).toBeVisible()
  await expect(table.getByText('Table · dbo · Lines')).toBeVisible()
  expect(requests.find(r => r.path === '/api/fleet/drift')?.body).toEqual({ snapshotId: 'golden', tags: ['QA', 'DEV'] })
})

test('verification only offers tagged connections, needs confirmation and reports what Down left behind', async ({ page }) => {
  const failed = {
    passed: false, scratchTargetName: 'Sandbox copy', versions: ['0001'], upChangedObjects: 1, log: ['Applying migration 0001.'],
    steps: [
      { name: 'Check migrations', status: 'Passed', detail: '1 migration(s) ready.' },
      { name: 'Apply Up', status: 'Passed', detail: 'Applied 0001.' },
      { name: 'Apply Down', status: 'Passed', detail: 'Rolled back 0001.' },
      { name: 'Compare schema', status: 'Failed', detail: '1 object(s) differ after Down.' }],
    differences: [{ key: 'Table|dbo|Orders', type: 'Table', status: 'Left behind by Down (it did not exist before Up)' }],
  }
  const requests = await setup(page, { '/api/fleet/verify': () => ({ json: failed }) })
  await page.getByRole('tab', { name: 'Verify migration' }).click()
  await expect(page.getByText('This really changes the scratch database.')).toBeVisible()
  const select = page.getByRole('combobox', { name: 'Scratch connection' })
  await expect(select.locator('option')).toHaveText(['Choose a scratch connection…', 'Sandbox copy'])
  await expect(page.getByRole('checkbox', { name: /0002_lines/ })).toBeDisabled()
  const run = page.getByRole('button', { name: 'Verify Up and Down' })
  await select.selectOption('sbx')
  await page.getByRole('checkbox', { name: /0001_orders/ }).check()
  await expect(run).toBeDisabled()
  await page.getByRole('checkbox', { name: /I understand this applies and rolls back/ }).check()
  await expect(run).toBeEnabled()
  await run.click()
  const result = page.getByRole('region', { name: 'Verification result' })
  await expect(result).toContainText('Verification failed')
  await expect(result).toContainText('1 object(s) differ after Down.')
  await expect(result).toContainText('Table · dbo · Orders')
  await expect(result).toContainText('Left behind by Down')
  expect(requests.find(r => r.path === '/api/fleet/verify')?.body).toEqual({ scratchTargetId: 'sbx', versions: ['0001'] })
})

test('verification explains how to enable a scratch connection when none is tagged', async ({ page }) => {
  await setup(page, { '/api/targets': () => ({ json: [{ id: 'prod', name: 'Production', tags: ['PROD'], connectionStringMasked: '********' }] }) })
  await page.getByRole('tab', { name: 'Verify migration' }).click()
  await expect(page.getByText(/No connection is tagged SCRATCH or SANDBOX or VERIFY yet/)).toBeVisible()
  await expect(page.getByRole('button', { name: 'Verify Up and Down' })).toBeDisabled()
})
