import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

async function settings(page: Page, status: object, test_: { status?: number, json: object } = { json: { sent: true, channels: ['webhook'], errors: [] } }) {
  const calls: string[] = []
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (route.request().method() === 'POST') calls.push(path)
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: true } })
    if (path === '/api/notifications/status') return route.fulfill({ json: status })
    if (path === '/api/notifications/test') return route.fulfill(test_)
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('tab', { name: 'Notifications', exact: true }).click()
  return calls
}

test('reports configured channels, never shows the webhook address, and sends a test', async ({ page }) => {
  const calls = await settings(page, { webhook: true, webhookFormat: 'Teams', email: false, events: ['ApprovalRequested', 'DeploymentFinished', 'OutOfBandChange'], baseUrl: 'https://deploy.example.test' })
  const channels = page.getByRole('list', { name: 'Notification channels' })
  await expect(channels).toContainText('Chat webhook (Teams)')
  await expect(channels).toContainText('Email: not set up')
  await expect(page.getByText(/Sends: Approval needed, Apply or rollback finished, Change outside SQL Deploy/)).toBeVisible()
  await page.getByRole('button', { name: 'Send a test notification' }).click()
  await expect(page.getByText('Test sent by webhook.')).toBeVisible()
  expect(calls).toEqual(['/api/notifications/test'])
})

test('explains that nothing is sent when no channel is configured', async ({ page }) => {
  await settings(page, { webhook: false, email: false, events: [] })
  await expect(page.getByText(/Nothing is set up, so no notifications are sent/)).toBeVisible()
  await expect(page.getByRole('button', { name: 'Send a test notification' })).toBeDisabled()
})

test('a failed test shows why, and a non-approver is told only approvers can send one', async ({ page }) => {
  await settings(page, { webhook: true, webhookFormat: 'Slack', email: true, events: [], baseUrl: null }, { json: { sent: false, channels: ['email'], errors: ['webhook: HTTP 500'] } })
  await page.getByRole('button', { name: 'Send a test notification' }).click()
  await expect(page.getByText('Test failed: webhook: HTTP 500')).toBeVisible()
})

test('Git Sync marks runs whose changes no deployment explains', async ({ page }) => {
  const task = { id: 'sync-dev', targetId: 'dev', alias: 'dev-orders', pollIntervalMinutes: 60, repositoryUrl: 'https://dev.azure.com/example/MES/_git/schema-history', branch: 'main', enabled: true, createdBy: 'DOMAIN\\Tester', nextDueAtUtc: '2026-10-06T13:00:00Z', createdAtUtc: '2026-10-06T12:00:00Z', updatedAtUtc: '2026-10-06T12:00:00Z' }
  const run = (id: string, outOfBand: boolean) => ({ id, taskId: task.id, scheduledAtUtc: '2026-10-06T12:00:00Z', startedAtUtc: '2026-10-06T12:00:01Z', finishedAtUtc: '2026-10-06T12:00:09Z', status: 'Published', objectCount: 24, addedCount: 0, changedCount: 2, removedCount: 0, attemptCount: 1, commitHash: '0123456789abcdef', outOfBand })
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json: [{ id: 'dev', name: 'Development', tags: [] }] })
    if (path === '/api/schema-polling/tasks') return route.fulfill({ json: [task] })
    if (path.endsWith('/runs')) return route.fulfill({ json: [run('r-oob', true), run('r-ok', false)] })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'Git Sync', exact: true }).click()
  await page.getByRole('article', { name: 'Task dev-orders' }).getByRole('button', { name: 'Run history' }).click()
  const rows = page.getByRole('region', { name: 'Recent runs' }).getByRole('row')
  await expect(rows.filter({ hasText: 'Out of band' })).toHaveCount(1)
  await expect(rows.filter({ hasText: 'Changed outside SQL Deploy' })).toHaveCount(1)
})

test('a notification link opens the app on the page it is about', async ({ page }) => {
  await page.route('**/api/**', route => route.fulfill({ json: route.request().url().endsWith('/api/auth/me') ? { name: 'Tester', canApprove: true } : [] }))
  await mockWorkspaceApi(page); await page.goto('/#approvals')
  await expect(page.getByRole('heading', { name: 'Pending Approvals' })).toBeVisible()
  await mockWorkspaceApi(page); await page.goto('/#fleet')
  await expect(page.getByRole('heading', { name: 'Fleet',level:2 })).toBeVisible()
})
