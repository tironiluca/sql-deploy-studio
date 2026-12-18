import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

const repositoryUrl = 'https://example.invalid/org/repo.git'
const savedTask = {
  id:'saved-task', targetId:'source-connection', alias:'source-task', repositoryUrl, branch:'main',
  pollIntervalMinutes:60, enabled:false, createdBy:'Tester',
  nextDueAtUtc:'2026-10-06T12:00:00Z', createdAtUtc:'2026-10-06T12:00:00Z', updatedAtUtc:'2026-10-06T12:00:00Z',
}

async function openNewTask(page: Page) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/me') return route.fulfill({ json:{ name:'Tester', canApprove:true } })
    if (path === '/api/targets') return route.fulfill({ json:[
      { id:'source-connection', name:'Source connection', tags:[] },
      { id:'new-connection', name:'New connection', tags:[] },
    ] })
    if (path === '/api/schema-polling/tasks') return route.fulfill({ json:[savedTask] })
    return route.fulfill({ json:[] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name:'Git Sync', exact:true }).click()
  await expect(page.getByRole('article', { name:'Task source-task' })).toBeVisible()
  await page.getByRole('button', { name:'New task', exact:true }).click()
  await page.getByLabel('Saved Git repository').selectOption(savedTask.id)
}

test('reuses saved repository and PAT for branch discovery and a new connection task', async ({ page }, testInfo) => {
  await openNewTask(page)
  await expect(page.getByLabel('Repository URL')).toHaveValue(repositoryUrl)
  await expect(page.getByLabel('Personal access token')).toHaveValue('')
  await expect(page.getByLabel('Personal access token')).not.toHaveAttribute('required')
  await page.getByLabel('Connection', { exact:true }).selectOption('new-connection')
  await page.getByLabel('Task alias').fill('new-task')
  await page.route('**/api/schema-polling/tasks/discover-branches', route => {
    expect(route.request().postDataJSON()).toEqual({ repositoryUrl, personalAccessToken:'', credentialSourceTaskId:savedTask.id })
    return route.fulfill({ json:{ branches:['develop', 'main'] } })
  })
  await page.getByRole('button', { name:'Discover branches' }).click()
  await expect(page.getByText('2 branches found.', { exact:false })).toBeVisible()
  const branch = page.getByRole('combobox', { name:'Branch', exact:true })
  await expect(branch).toHaveValue('main')
  await expect(branch.locator('option')).toHaveText(['develop', 'main'])
  await branch.selectOption('develop')
  await page.screenshot({ path:testInfo.outputPath('saved-git-repository-desktop.png'), fullPage:true })
  await page.setViewportSize({ width:390, height:844 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('saved-git-repository-mobile.png'), fullPage:true })
  await page.route('**/api/schema-polling/tasks', route => {
    if (route.request().method() !== 'POST') return route.fallback()
    const request = route.request().postDataJSON()
    expect(request).toMatchObject({ targetId:'new-connection', repositoryUrl, personalAccessToken:'', credentialSourceTaskId:savedTask.id, branch:'develop', alias:'new-task' })
    return route.fulfill({ status:201, json:{ ...savedTask, ...request, id:'new-task' } })
  })
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  await expect(page.getByRole('article', { name:'Task new-task', exact:true })).toBeVisible()
})

test('requires a fresh PAT if the repository changes and allows manual setup', async ({ page }) => {
  await openNewTask(page)
  await page.getByLabel('Repository URL').fill('https://other.invalid/repo.git')
  await expect(page.getByLabel('Personal access token')).toHaveAttribute('required')
  await expect(page.getByRole('button', { name:'Discover branches' })).toBeDisabled()
  await page.getByLabel('Personal access token').fill('replacement-test-pat')
  await expect(page.getByRole('button', { name:'Discover branches' })).toBeEnabled()
  await page.getByLabel('Saved Git repository').selectOption('')
  await expect(page.getByLabel('Repository URL')).toHaveValue('')
  await expect(page.getByLabel('Personal access token')).toHaveValue('')
  await expect(page.getByLabel('Personal access token')).toHaveAttribute('required')
})
