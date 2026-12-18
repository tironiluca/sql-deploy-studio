import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

const base = {
  id: 'run', mode: 'Apply', status: 'Running', requestedBy: 'Tester', createdAt: '2026-10-06T12:00:00Z', versions: ['0001'],
  targets: [{ targetId: 'dev', targetName: 'Development', status: 'Running', startedAt: '2026-10-06T12:00:01Z' }], logs: [],
}

// Serves one running deployment and applies the control requests to it, like the API would.
async function openRunning(page: Page, overrides: Record<string, unknown> = {}) {
  const calls: string[] = []
  let detail: Record<string, unknown> = { ...base, ...overrides }
  await page.route('**/api/**', async route => {
    const request = route.request(); const path = new URL(request.url()).pathname
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: false } })
    if (path === '/api/deployments') return route.fulfill({ json: [{ id: 'run', mode: 'Apply', status: detail.status, requestedBy: 'Tester', createdAt: base.createdAt, targetCount: 1 }] })
    if (path === '/api/deployments/run') return route.fulfill({ json: detail })
    if (path === '/api/deployments/run/pause') { calls.push('pause'); detail = { ...detail, pauseRequestedAtUtc: '2026-10-06T12:01:00Z', pauseRequestedBy: 'Tester' }; return route.fulfill({ json: {} }) }
    if (path === '/api/deployments/run/resume') { calls.push('resume'); detail = { ...detail, pauseRequestedAtUtc: undefined, pauseRequestedBy: undefined }; return route.fulfill({ json: {} }) }
    if (path === '/api/deployments/run/cancel') {
      calls.push('cancel:' + request.postDataJSON().reason)
      detail = { ...detail, cancellationRequestedAtUtc: '2026-10-06T12:02:00Z', cancellationRequestedBy: 'Tester' }
      return route.fulfill({ status: 202, json: {} })
    }
    if (path === '/api/deployments/run/steps') return route.fulfill({ json: { steps: [] } })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'History', exact: true }).click()
  await page.getByRole('row').filter({ hasText: 'Tester' }).click()
  await expect(page.getByRole('heading', { name: /Apply — Running/ })).toBeVisible()
  return calls
}

test('a running deployment can be paused, resumed and cancelled by someone allowed to control it', async ({ page }) => {
  const calls = await openRunning(page, { canControl: true })
  const controls = page.getByRole('region', { name: 'Execution controls' })

  await controls.getByRole('button', { name: 'Pause', exact: true }).click()
  await expect(controls).toContainText('Pause requested by Tester')
  await expect(controls).toContainText('keeps its database locks')
  await controls.getByRole('button', { name: 'Resume', exact: true }).click()
  await expect(controls.getByRole('button', { name: 'Pause', exact: true })).toBeVisible()

  page.once('dialog', dialog => { expect(dialog.message()).toContain('may then need reconciliation'); void dialog.accept('Wrong server') })
  await controls.getByRole('button', { name: 'Cancel deployment' }).click()
  await expect(controls).toContainText('Cancellation requested by Tester')
  await expect(controls.getByRole('button')).toHaveCount(0)
  expect(calls).toEqual(['pause', 'resume', 'cancel:Wrong server'])
})

test('dismissing the cancel prompt leaves the deployment running', async ({ page }) => {
  const calls = await openRunning(page, { canControl: true })
  page.once('dialog', dialog => void dialog.dismiss())
  await page.getByRole('button', { name: 'Cancel deployment' }).click()
  await expect(page.getByRole('button', { name: 'Cancel deployment' })).toBeEnabled()
  expect(calls).toEqual([])
})

test('someone who may not control the run sees the state but no buttons', async ({ page }) => {
  await openRunning(page, { canControl: false, pauseRequestedAtUtc: '2026-10-06T12:01:00Z', pauseRequestedBy: 'Approver' })
  const controls = page.getByRole('region', { name: 'Execution controls' })
  await expect(controls).toContainText('Pause requested by Approver')
  await expect(controls.getByRole('button')).toHaveCount(0)
})

test('a finished deployment offers no execution controls', async ({ page }) => {
  await openRunning(page, { status: 'Running' })
  await page.route('**/api/deployments/run', route => route.fulfill({ json: { ...base, status: 'Succeeded', canControl: false } }))
  await page.getByRole('row').filter({ hasText: 'Tester' }).click()
  await expect(page.getByRole('region', { name: 'Execution controls' })).toHaveCount(0)
})

test('history says when older log entries are not displayed', async ({ page }) => {
  await openRunning(page, { logsTruncated: true, logs: [{ targetId: 'dev', targetName: 'Development', level: 'sql', message: 'row', timestamp: '2026-10-06T12:00:02Z' }] })
  await page.getByRole('tab', { name: 'Logs', exact: true }).click()
  await expect(page.getByText('Showing the latest 1 log entries; earlier entries are kept but not displayed.')).toBeVisible()
})
