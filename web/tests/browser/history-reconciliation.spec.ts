import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

async function openHistory(page: Page, status = 'NeedsReconciliation', permissions = 'All', alreadyReviewed = false) {
  let reviewed = alreadyReviewed, listReads = 0, stepReads = 0, detailReads = 0
  const writes: { path: string, body: { notes: string, acknowledgeUnknown: boolean } }[] = []
  const deployment = { id: 'interrupted', mode: 'Apply', status, requestedBy: 'Operator', createdAt: '2026-10-20T08:00:00Z', targetCount: 1 }
  const summary = () => ({ ...deployment, status: reviewed && !alreadyReviewed ? 'Failed' : status })
  await page.route('**/api/**', route => {
    const request = route.request(), path = new URL(request.url()).pathname
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Operator', canApprove: true } })
    if (request.method() !== 'GET') writes.push({ path, body: request.postDataJSON() })
    if (path === '/api/deployments') { listReads++; return route.fulfill({ json: [summary()] }) }
    if (path === '/api/deployments/interrupted') {
      detailReads++
      return route.fulfill({ json: { ...summary(), versions: ['0001'], targets: [], logs: [] } })
    }
    if (path === '/api/deployments/interrupted/steps') {
      stepReads++
      return route.fulfill({ json: {
        steps: [{ id: 'step', targetName: 'Production connection', version: '0001', direction: 'Up', state: reviewed ? 'Reviewed' : 'NeedsReconciliation', transactionMode: 'External', scriptHash: 'A'.repeat(64), startedAtUtc: '2026-10-20T08:01:00Z' }],
        reconciledAtUtc: reviewed ? '2026-10-20T09:00:00Z' : null, reconciledBy: reviewed ? 'Operator' : null,
      } })
    }
    if (path === '/api/deployments/interrupted/reconcile') {
      if (!request.postDataJSON().acknowledgeUnknown) return route.fulfill({ status: 409, json: { message: 'Inspect SQL effects and repair migration history, then acknowledge the manual review.' } })
      reviewed = true
      return route.fulfill({ json: { status: 'Failed' } })
    }
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page)
  await page.route('**/api/workspace/session', route => route.fulfill({ json: {
    userId: 'operator', name: 'Operator', workspaceId: 'project:test-project', isAdministrator: false,
    workspaces: [{ id: 'project:test-project', name: 'Test project', permissions }],
  } }))
  await page.goto('/#history')
  await expect(page.getByRole('row').filter({ hasText: 'Operator' })).toBeVisible()
  return { writes, get listReads() { return listReads }, get stepReads() { return stepReads }, get detailReads() { return detailReads } }
}

test('history opens reconciliation directly and records an explicit review without retrying SQL', async ({ page }) => {
  const state = await openHistory(page)
  expect(state.stepReads).toBe(0)
  await page.getByRole('button', { name: 'Reconcile', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: 'Reconcile deployment', exact: true })
  await expect(dialog.getByRole('cell', { name: 'Production connection', exact: true })).toBeVisible()
  expect(state.detailReads).toBe(0)
  expect(state.writes).toEqual([])
  const record = dialog.getByRole('button', { name: 'Check receipts and record review', exact: true })
  await expect(record).toBeDisabled()
  await dialog.getByLabel('Recovery review notes').fill('Inspected SQL effects and repaired migration history.')
  await record.click()
  await expect(dialog.getByRole('alert')).toContainText('acknowledge')
  expect(state.writes).toEqual([{ path: '/api/deployments/interrupted/reconcile', body: { notes: 'Inspected SQL effects and repaired migration history.', acknowledgeUnknown: false } }])
  const readsBeforeReview = state.listReads
  await dialog.getByRole('checkbox').check()
  await record.click()
  await expect(dialog.getByRole('status')).toContainText('Reviewed by Operator')
  await expect(record).toHaveCount(0)
  await expect.poll(() => state.listReads).toBeGreaterThan(readsBeforeReview)
  await expect(page.getByRole('row').filter({ hasText: 'Operator' })).toContainText('Failed')
  expect(state.writes).toHaveLength(2)
  expect(state.writes[1]).toEqual({ path: '/api/deployments/interrupted/reconcile', body: { notes: 'Inspected SQL effects and repaired migration history.', acknowledgeUnknown: true } })
  await dialog.getByRole('button', { name: 'Close reconciliation' }).click()
  await expect(dialog).toHaveCount(0)
})

for (const status of ['PartiallyApplied', 'RollbackFailed']) {
  test(`${status} runs offer reconciliation from history`, async ({ page }) => {
    await openHistory(page, status)
    await page.getByRole('button', { name: 'Reconcile', exact: true }).click()
    await expect(page.getByRole('dialog').getByLabel('Recovery review notes')).toBeVisible()
  })
}

for (const permissions of ['View,Query,Deploy', 'View,Query,Approve', 'View,Deploy,Approve']) {
  test(`reconciliation requires all permissions (${permissions})`, async ({ page }) => {
    const state = await openHistory(page, 'NeedsReconciliation', permissions)
    await expect(page.getByRole('button', { name: 'Reconcile', exact: true })).toHaveCount(0)
    expect(state.stepReads).toBe(0)
  })
}

test('ordinary failed and running deployments have no reconciliation shortcut', async ({ page }) => {
  await openHistory(page, 'Failed')
  await expect(page.getByRole('button', { name: 'Reconcile', exact: true })).toHaveCount(0)
  await page.route('**/api/deployments', route => route.fulfill({ json: [{ id: 'running', mode: 'Apply', status: 'Running', requestedBy: 'Operator', createdAt: '2026-10-20T08:00:00Z', targetCount: 1 }] }))
  await page.reload()
  await expect(page.getByRole('row').filter({ hasText: 'Operator' })).toContainText('Running')
  await expect(page.getByRole('button', { name: 'Reconcile', exact: true })).toHaveCount(0)
})

test('an existing reconciliation is displayed without another review form', async ({ page }) => {
  const state = await openHistory(page, 'PartiallyApplied', 'All', true)
  await page.getByRole('button', { name: 'Reconcile', exact: true }).click()
  const dialog = page.getByRole('dialog')
  await expect(dialog.getByRole('status')).toContainText('Reviewed by Operator')
  await expect(dialog.getByLabel('Recovery review notes')).toHaveCount(0)
  expect(state.writes).toEqual([])
})

test('a journal error can be retried by reopening reconciliation', async ({ page }) => {
  const state = await openHistory(page)
  await page.route('**/api/deployments/interrupted/steps', route => route.fulfill({ status: 503, json: { message: 'Journal unavailable.' } }))
  await page.getByRole('button', { name: 'Reconcile', exact: true }).click()
  const dialog = page.getByRole('dialog')
  await expect(dialog.getByRole('alert')).toContainText('Journal unavailable.')
  await expect(dialog.getByLabel('Recovery review notes')).toHaveCount(0)
  await dialog.getByRole('button', { name: 'Close reconciliation' }).click()
  await page.unroute('**/api/deployments/interrupted/steps')
  await page.getByRole('button', { name: 'Reconcile', exact: true }).click()
  await expect(dialog.getByLabel('Recovery review notes')).toBeVisible()
  expect(state.writes).toEqual([])
})

test('the reconciliation dialog works on mobile and closes with Escape', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 390, height: 844 })
  const state = await openHistory(page)
  const shortcut = page.getByRole('button', { name: 'Reconcile', exact: true })
  await shortcut.focus()
  await page.keyboard.press('Enter')
  const dialog = page.getByRole('dialog')
  await expect(dialog.getByLabel('Recovery review notes')).toBeVisible()
  const bounds = await dialog.boundingBox()
  expect(bounds!.x).toBeGreaterThanOrEqual(0)
  expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(390)
  await page.screenshot({ path: testInfo.outputPath('reconciliation-mobile.png'), fullPage: true })
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
  await expect(shortcut).toBeFocused()
  expect(state.writes).toEqual([])
})
