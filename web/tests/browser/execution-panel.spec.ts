import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const requestedAt = '2026-10-20T11:21:00Z'
const targets = Array.from({ length: 6 }, (_, index) => ({
  targetId: `qa-${index}`, targetName: index < 2 ? 'Orders QA' : `QA connection ${index + 1}`,
  status: index === 1 ? 'NeedsReconciliation' : 'Succeeded', startedAt: requestedAt, finishedAt: '2026-10-20T11:21:27Z',
  connectionContext: { profileName: 'Deployment account', server: `192.0.2.${index + 1}\\sql`, database: 'APP_ORDERS' },
  message: index === 1 ? 'Execution was interrupted or its worker lease expired. SQL may have committed. Reconcile migration history and database state before creating another request.' : undefined,
}))
const detail = {
  id: 'run', mode: 'Apply', status: 'NeedsReconciliation', requestedBy: 'DOMAIN\\Requester', approvedBy: 'DOMAIN\\Approver', createdAt: requestedAt,
  versions: ['01'], targets,
  logs: Array.from({ length: 80 }, (_, index) => ({ targetId: `qa-${index % 6}`, targetName: targets[index % 6].targetName,
    level: index % 2 ? 'error' : 'info', message: `Message ${index}: ${index % 2 ? 'Review database state' : 'Migration committed'}`, timestamp: requestedAt })),
}

async function openPanel(page: Page, overrides: Record<string, unknown> = {}) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/deployments') return route.fulfill({ json: [{ ...detail, ...overrides, targetCount: 6 }] })
    if (path === '/api/deployments/run') return route.fulfill({ json: { ...detail, ...overrides } })
    if (path === '/api/deployments/run/steps') return route.fulfill({ json: { steps: [] } })
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: true } })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page)
  await page.goto('/#history')
  await page.getByRole('row').filter({ hasText: 'DOMAIN\\Requester' }).click()
  await expect(page.getByRole('region', { name: 'Deployment execution', exact: true })).toBeVisible()
}

for (const viewport of [{ width: 1440, height: 900 }, { width: 1366, height: 768 }, { width: 390, height: 844 }]) {
  test(`execution panel keeps its header and navigation reachable at ${viewport.width}×${viewport.height}`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport)
    await openPanel(page)
    await expect(page.getByLabel('Connection outcomes')).toContainText('5Succeeded')
    await page.getByLabel('Needs attention only', { exact: true }).check()
    await expect(page.locator('.execution-targets > li')).toHaveCount(1)
    await page.screenshot({ path: testInfo.outputPath('execution-connections.png') })
    await page.getByRole('button', { name: 'Review recovery', exact: true }).click()
    const journal = page.getByRole('region', { name: 'Migration step journal', exact: true })
    await expect(journal.getByLabel('Recovery review notes')).toBeVisible()
    await journal.getByLabel('Recovery review notes').fill('Keep this review draft while checking logs.')
    await page.getByRole('tab', { name: 'Connections', exact: true }).click()
    await page.getByRole('button', { name: 'View logs for Orders QA', exact: true }).click()
    await expect(page.getByLabel('Log server', { exact: true })).toHaveValue('qa-1')
    await expect(page.getByLabel('Deployment logs', { exact: true })).toContainText('Message 1:')
    await expect(page.getByLabel('Deployment logs', { exact: true })).not.toContainText('Message 0:')
    await page.getByLabel('Log server', { exact: true }).selectOption('')
    await page.getByLabel('Log level', { exact: true }).selectOption('error')
    await page.getByLabel('Search logs', { exact: true }).fill('Message 7:')
    await expect(page.getByLabel('Deployment logs', { exact: true })).toContainText('Message 7:')
    await expect(page.locator('.execution-log-meta')).toContainText('1 of 80 entries')
    await page.getByLabel('Search logs', { exact: true }).clear()
    await page.getByLabel('Log level', { exact: true }).selectOption('')
    await page.getByLabel('Follow latest', { exact: true }).uncheck()
    await page.getByLabel('Deployment logs', { exact: true }).evaluate(element => { element.scrollTop = element.scrollHeight })
    await expect(page.getByRole('heading', { name: /Apply — NeedsReconciliation/ })).toBeInViewport()
    await expect(page.getByRole('tab', { name: 'Connections', exact: true })).toBeInViewport()
    await page.screenshot({ path: testInfo.outputPath('execution-logs.png') })
    await page.getByRole('tab', { name: /Recovery/ }).click()
    await expect(journal.getByLabel('Recovery review notes')).toHaveValue('Keep this review draft while checking logs.')
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(viewport.width)
    const size = await page.locator('.history-page').evaluate(element => ({ height: element.clientHeight, content: element.scrollHeight }))
    expect(size.content).toBeLessThanOrEqual(size.height + 1)
  })
}

test('tabs support keyboard navigation and pending requests link to approval review', async ({ page }) => {
  await openPanel(page, { status: 'PendingApproval', targets: [], logs: [], approvedBy: undefined })
  await page.getByRole('tab', { name: 'Connections', exact: true }).focus()
  await page.keyboard.press('ArrowRight')
  await expect(page.getByRole('tab', { name: 'Logs', exact: true })).toBeFocused()
  await expect(page.getByRole('tab', { name: 'Logs', exact: true })).toHaveAttribute('aria-selected', 'true')
  await page.keyboard.press('End')
  await expect(page.getByRole('tab', { name: 'Recovery', exact: true })).toBeFocused()
  await page.keyboard.press('Home')
  await expect(page.getByRole('tab', { name: 'Connections', exact: true })).toBeFocused()
  await page.getByRole('button', { name: 'Review approval', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Pending Approvals', exact: true })).toBeVisible()
})

test('scrolling back pauses log following and enabling it returns to the latest entry', async ({ page }) => {
  await openPanel(page, { status: 'Running', targets: targets.map(target => ({ ...target, status: 'Running' })), canControl: true })
  await page.getByRole('tab', { name: 'Logs', exact: true }).click()
  const logs = page.getByLabel('Deployment logs', { exact: true })
  await expect.poll(() => logs.evaluate(element => element.scrollHeight - element.scrollTop - element.clientHeight)).toBeLessThan(2)
  await logs.evaluate(element => { element.scrollTop = 0 })
  await expect(page.getByLabel('Follow latest', { exact: true })).not.toBeChecked()
  await page.getByLabel('Follow latest', { exact: true }).check()
  await expect.poll(() => logs.evaluate(element => element.scrollHeight - element.scrollTop - element.clientHeight)).toBeLessThan(2)
  await expect(page.getByRole('button', { name: 'Pause', exact: true })).toBeInViewport()
})
