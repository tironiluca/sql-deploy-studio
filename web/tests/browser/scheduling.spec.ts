import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

const targets = [{ id: 'dev', name: 'Development', tags: ['DEV'], connectionStringMasked: '********' }]
const migrations = [
  { file: '0001_create_users.sql', version: '0001', hasDown: true, modifiedAt: '2026-10-01T12:00:00Z' },
  { file: '0002_purge.sql', version: '0002', hasDown: false, modifiedAt: '2026-10-02T12:00:00Z' },
]
const lint = [
  { version: '0001', file: '0001_create_users.sql', worst: null, findings: [] },
  { version: '0002', file: '0002_purge.sql', worst: 'High', findings: [
    { severity: 'High', code: 'TRUNCATE', message: 'Removes every row from a table.', line: 3 },
    { severity: 'Warning', code: 'NO_DOWN', message: 'There is no Down script: this migration cannot be rolled back.' }] },
]

const localInput = (date: Date) => {
  const two = (n: number) => String(n).padStart(2, '0')
  return `${date.getFullYear()}-${two(date.getMonth() + 1)}-${two(date.getDate())}T${two(date.getHours())}:${two(date.getMinutes())}`
}

async function openDeploy(page: Page) {
  const writes: any[] = []
  await page.route('**/api/**', async route => {
    const request = route.request(); const path = new URL(request.url()).pathname
    if (path === '/api/targets') return route.fulfill({ json: targets })
    if (path === '/api/migrations') return route.fulfill({ json: migrations })
    if (path === '/api/migrations/lint') return route.fulfill({ json: lint.filter(item => (new URL(request.url()).searchParams.getAll('versions')).includes(item.version)) })
    if (path === '/api/deployments' && request.method() === 'POST') { writes.push(request.postDataJSON()); return route.fulfill({ json: { deploymentId: 'r1', status: 'PendingApproval' } }) }
    if (path === '/api/deployments/r1') return route.fulfill({ json: { id: 'r1', mode: 'Apply', status: 'PendingApproval', requestedBy: 'Tester', createdAt: '2026-10-06T12:00:00Z', versions: ['0001'], targets: [], logs: [] } })
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: false } })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'Deploy', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Choose an operation' })).toBeVisible()
  return writes
}

test('shows static-check findings for the selected migrations without blocking the request', async ({ page }) => {
  await openDeploy(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await expect(page.getByRole('button', { name: 'Next: Connections', exact: true })).toBeEnabled()
  await expect(page.getByRole('button', { name: /Step \d+: Checks/ })).toHaveCount(0)
  await page.getByRole('checkbox', { name: /0002_purge/ }).check()
  await page.getByRole('button', { name: 'Next: Checks', exact: true }).click()
  const checks = page.getByRole('region', { name: 'Migration checks', exact: true })
  await expect(checks).toContainText('Removes every row from a table.')
  await expect(checks).toContainText('line 3')
  await expect(checks).toContainText('1 high')
  await expect(checks).toContainText('advisory')
  await expect(page.getByRole('button', { name: 'Next: Connections', exact: true })).toBeEnabled()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: /Development/ }).check()
  await expect(page.getByRole('button', { name: 'Request approval', exact: true })).toBeEnabled()
})

test('scheduling a start sends the UTC time and rejects a time in the past', async ({ page }) => {
  const writes = await openDeploy(page)
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: /Development/ }).check()

  const field = page.getByLabel('Start at (optional)')
  const submit = page.getByRole('button', { name: 'Request approval', exact: true })
  await expect(field).toBeVisible()
  await expect(submit).toBeEnabled()

  await field.fill(localInput(new Date(Date.now() - 3_600_000)))
  await expect(page.getByText('Choose a time in the future.')).toBeVisible()
  await expect(submit).toBeDisabled()

  const when = new Date(Date.now() + 26 * 3_600_000); when.setSeconds(0, 0)
  await field.fill(localInput(when))
  await expect(page.getByText('Choose a time in the future.')).toHaveCount(0)
  await expect(page.getByRole('region', { name: 'Review deployment' })).toContainText('Start')
  await submit.click()
  await expect(page.getByRole('status').filter({ hasText: 'Awaiting approval' })).toBeVisible()
  expect(writes).toHaveLength(1)
  expect(writes[0].scheduledForUtc).toBe(when.toISOString())
})

test('dry runs have no schedule field and send none', async ({ page }) => {
  const writes = await openDeploy(page)
  await page.getByRole('radio', { name: /Test in a transaction/ }).check()
  await page.getByRole('button', { name: 'Next: Migrations', exact: true }).click()
  await page.getByRole('checkbox', { name: /0001_create_users/ }).check()
  await page.getByRole('button', { name: 'Next: Connections', exact: true }).click()
  await page.getByRole('checkbox', { name: /Development/ }).check()
  await expect(page.getByLabel('Start at (optional)')).toHaveCount(0)
  await page.getByRole('button', { name: 'Start dry run', exact: true }).click()
  await expect.poll(() => writes.length).toBe(1)
  expect(writes[0]).not.toHaveProperty('scheduledForUtc')
})

const inTwoDays = new Date(Date.now() + 2 * 86_400_000).toISOString()
const pending = { id: 'p1', mode: 'Apply', status: 'PendingApproval', requestedBy: 'Alice', createdAt: '2026-10-06T12:00:00Z', targetCount: 2, scheduledForUtc: inTwoDays }
const ownPending = { id: 'p2', mode: 'Apply', status: 'PendingApproval', requestedBy: 'Tester', createdAt: '2026-10-06T12:30:00Z', targetCount: 1 }
const scheduledItem = { id: 's1', mode: 'Apply', status: 'Scheduled', requestedBy: 'Alice', createdAt: '2026-10-05T12:00:00Z', targetCount: 3, approvedBy: 'Bob', scheduledForUtc: inTwoDays }

async function openApprovals(page: Page, canApprove = true, canApproveOwnRequests = false, ownScheduled = false) {
  const calls: { path: string, body: any }[] = []
  await page.route('**/api/**', async route => {
    const request = route.request(); const path = new URL(request.url()).pathname
    if (request.method() === 'POST') calls.push({ path, body: request.postDataJSON() })
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove, canApproveOwnRequests } })
    if (path === '/api/deployments') return route.fulfill({ json: [pending, { ...ownPending, ...(ownScheduled ? { scheduledForUtc: inTwoDays } : {}) }, scheduledItem] })
    if (path === '/api/deployments/p1/preview') return route.fulfill({ json: {
      id: 'p1', mode: 'Apply', requestedBy: 'Alice', createdAt: pending.createdAt, scheduledForUtc: inTwoDays,
      targets: [{ id: 'dev', name: 'Development', tags: [] }],
      migrations: [{ version: '0002', direction: 'Up', sql: 'TRUNCATE TABLE dbo.Orders;', findings: [
        { severity: 'High', code: 'TRUNCATE', message: 'Removes every row from a table.', line: 1 },
        { severity: 'Warning', code: 'NO_DOWN', message: 'There is no Down script.' }] }] } })
    if (/\/api\/deployments\/\w+\/cancel$/.test(path)) return route.fulfill({ json: { status: 'Cancelled' } })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'Approvals', exact: true }).click()
  return calls
}

test('approvals show the start time, label scheduled approvals and flag risky statements in the preview', async ({ page }) => {
  await openApprovals(page)
  const row = page.getByRole('row', { name: /Alice/ }).first()
  await expect(row.getByRole('button', { name: 'Approve & schedule' })).toBeVisible()
  await expect(page.getByRole('row', { name: /Tester/ }).getByRole('button', { name: 'Approve & run' })).toBeVisible()
  await row.getByRole('button', { name: 'Preview' }).click()
  const preview = page.getByRole('region', { name: 'Deployment approval preview' })
  await expect(preview).toContainText('Static checks')
  await expect(preview).toContainText('Removes every row from a table.')
  await expect(preview).toContainText('1 high')
  await expect(preview).toContainText('once approved')
})

test('approval review makes an external transaction boundary explicit',async({page})=>{
  await openApprovals(page)
  await page.route('**/api/deployments/p1/preview',route=>route.fulfill({json:{
    id:'p1',mode:'Apply',requestedBy:'Alice',createdAt:pending.createdAt,targets:[],
    migrations:[{version:'0002',direction:'Up',sql:'BEGIN TRAN; SELECT 1; COMMIT;',transactionMode:'External',findings:[]}],
  }}))
  await page.getByRole('row',{name:/Alice/}).first().getByRole('button',{name:'Preview',exact:true}).click()
  await expect(page.getByRole('region',{name:'Deployment approval preview'})).toContainText('SQL and its history row do not share one atomic commit')
})

for (const scheduled of [false, true]) test(`project administrators can approve their own ${scheduled ? 'scheduled' : 'immediate'} deployment requests`, async ({ page }) => {
  const calls = await openApprovals(page, true, true, scheduled)
  await page.route('**/api/deployments/p2', route => route.fulfill({ json: { ...ownPending, status: scheduled ? 'Scheduled' : 'Queued', ...(scheduled ? { scheduledForUtc: inTwoDays } : {}), versions: [], targets: [], logs: [] } }))
  const ownRow = page.getByRole('row', { name: /Tester/ })
  const approve = ownRow.getByRole('button', { name: scheduled ? 'Approve & schedule' : 'Approve & run' })
  await expect(ownRow).toContainText('(your request)')
  await expect(approve).toBeEnabled()
  await approve.click()
  await expect.poll(() => calls.some(c => c.path === '/api/deployments/p2/approve')).toBe(true)
  await expect(page.getByRole('heading', { name: 'Deployment History' })).toBeVisible()
})

test('other approvers must have someone else approve their own requests', async ({ page }) => {
  await openApprovals(page)
  const ownRow = page.getByRole('row', { name: /Tester/ })
  await expect(ownRow.getByRole('button', { name: 'Approve & run' })).toBeDisabled()
  await expect(ownRow).toContainText('Another approver must approve this request.')
  await expect(ownRow.getByRole('button', { name: 'Reject', exact: true })).toBeEnabled()
  await expect(ownRow.getByRole('button', { name: 'Withdraw', exact: true })).toBeEnabled()
  await expect(page.getByRole('row', { name: /Alice/ }).first().getByRole('button', { name: 'Approve & schedule' })).toBeEnabled()
})

test('the Windows approval policy also applies to project administrators', async ({ page }) => {
  await openApprovals(page, false, true)
  await expect(page.getByRole('row', { name: /Tester/ }).getByRole('button', { name: 'Approve & run' })).toBeDisabled()
})

test('a requester can withdraw their own pending request', async ({ page }) => {
  const calls = await openApprovals(page, false)
  page.on('dialog', dialog => dialog.accept('Wrong connections'))
  await expect(page.getByRole('row', { name: /Alice/ }).getByRole('button', { name: 'Withdraw' })).toHaveCount(0)
  await page.getByRole('row', { name: /Tester/ }).getByRole('button', { name: 'Withdraw' }).click()
  await expect.poll(() => calls.find(c => c.path === '/api/deployments/p2/cancel')?.body).toEqual({ reason: 'Wrong connections' })
})

test('approved scheduled deployments are listed and can be cancelled', async ({ page }) => {
  const calls = await openApprovals(page)
  page.on('dialog', dialog => dialog.accept(''))
  const section = page.getByRole('region', { name: 'Approved and scheduled' }).or(page.locator('section.approval-scheduled'))
  await expect(section).toContainText('Bob')
  await expect(section).toContainText('3')
  await section.getByRole('button', { name: 'Cancel' }).click()
  await expect.poll(() => calls.some(c => c.path === '/api/deployments/s1/cancel')).toBe(true)
})
