import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const pending = ['first', 'second'].map((id, index) => ({ id, mode: 'Apply', status: 'PendingApproval', requestedBy: `Requester ${index + 1}`, createdAt: '2026-10-20T08:00:00Z', targetCount: 1 }))

async function setup(page: Page) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/deployments') return route.fulfill({ json: pending })
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Approver', canApprove: true } })
    if (path.endsWith('/preview')) {
      const id = path.split('/')[3]
      return route.fulfill({ json: { ...pending.find(item => item.id === id), targets: [], migrations: [{ version: id, direction: 'Up', sql: `SELECT '${id}';` }] } })
    }
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page)
  await page.goto('/#approvals')
}

test('a delayed preview response cannot replace the currently selected request', async ({ page }) => {
  await setup(page)
  let release!: () => void
  const gate = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/deployments/first/preview', async route => {
    await gate
    await route.fulfill({ json: { ...pending[0], targets: [], migrations: [{ version: 'first', direction: 'Up', sql: "SELECT 'first';" }] } })
  })
  const firstRequested = page.waitForRequest('**/api/deployments/first/preview')
  await page.getByRole('row').filter({ hasText: 'Requester 1' }).getByRole('button', { name: 'Preview', exact: true }).click()
  await firstRequested
  await page.getByRole('row').filter({ hasText: 'Requester 2' }).getByRole('button', { name: 'Preview', exact: true }).click()
  const preview = page.getByRole('region', { name: 'Deployment approval preview', exact: true })
  await expect(preview).toContainText("SELECT 'second';")
  const received = page.waitForResponse('**/api/deployments/first/preview')
  release()
  await (await received).finished()
  await page.evaluate(() => new Promise(requestAnimationFrame))
  await expect(preview).toContainText("SELECT 'second';")
  await expect(preview).not.toContainText("SELECT 'first';")
})

test('an approval in progress blocks other decisions and reports the remaining approval quorum', async ({ page }) => {
  await setup(page)
  let release!: () => void
  const gate = new Promise<void>(resolve => { release = resolve })
  let writes = 0
  await page.route('**/api/deployments/first/approve', async route => {
    writes++
    await gate
    await route.fulfill({ json: { deploymentId: 'first', status: 'PendingApproval', policyApprovals: [{ environment: 'Production', approved: 1, required: 2 }] } })
  })
  const requested = page.waitForRequest('**/api/deployments/first/approve')
  await page.getByRole('row').filter({ hasText: 'Requester 1' }).getByRole('button', { name: 'Approve & run', exact: true }).click()
  await requested
  await expect(page.getByRole('button', { name: 'Approving…', exact: true })).toBeDisabled()
  await expect(page.getByRole('row').filter({ hasText: 'Requester 2' }).getByRole('button', { name: 'Approve & run', exact: true })).toBeDisabled()
  for (const button of await page.getByRole('button', { name: 'Reject', exact: true }).all()) await expect(button).toBeDisabled()
  release()
  await expect(page.getByRole('status')).toContainText('Production: 1 of 2 approvals')
  await expect(page.getByRole('row').filter({ hasText: 'Requester 2' }).getByRole('button', { name: 'Approve & run', exact: true })).toBeEnabled()
  expect(writes).toBe(1)
})
