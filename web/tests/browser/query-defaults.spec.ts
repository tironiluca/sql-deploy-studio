import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = [
  { id:'dev', name:'Development', tags:['DEV'], connectionStringMasked:'Server=dev' },
  { id:'test', name:'Testing', tags:['QA'], connectionStringMasked:'Server=test' },
]
const workspaces = [
  { id:'project:test-project', name:'Test project', permissions:'All' },
  { id:'project:other', name:'Other project', permissions:'All' },
]

async function setup(page:Page, sql:any = null, other:Record<string, any> = {}) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json:targets })
    if (path.endsWith('/catalog')) return route.fulfill({ json:{ tables:[], views:[], routines:[] } })
    return route.fulfill({ json:[] })
  })
  const values = await mockWorkspaceApi(page, sql, other)
  const sessionRequests:Array<string | undefined> = []
  await page.route('**/api/workspace/session', route => {
    const requested = route.request().headers()['x-sqldeploy-workspace']
    sessionRequests.push(requested)
    return route.fulfill({ json:{ userId:'test-user', name:'Tester', workspaceId:requested ?? 'project:test-project', isAdministrator:false, workspaces } })
  })
  return { values, sessionRequests }
}

test('a connection made default in the explorer is where new Query sessions start, in that workspace only', async ({ page }) => {
  const { values } = await setup(page)
  await page.goto('/#query')
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
  await expect(page.getByRole('button', { name:'Make default', exact:true })).toBeEnabled()
  await page.getByRole('checkbox', { name:'Development DEV' }).uncheck()
  await expect(page.getByRole('button', { name:'Make default', exact:true })).toBeDisabled()
  await page.getByRole('checkbox', { name:'Testing QA' }).check()
  await page.getByRole('button', { name:'Make default', exact:true }).click()
  await expect(page.getByRole('button', { name:'Clear default', exact:true })).toBeVisible()
  await expect(page.locator('.query-connection-default')).toHaveCount(1)
  await expect.poll(() => values.get('sql')?.value.query.defaultConnections).toEqual({ 'project:test-project':'test' })

  await page.reload()
  await expect(page.getByRole('checkbox', { name:'Testing QA' })).toBeChecked()
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).not.toBeChecked()
  await page.getByRole('tab', { name:'Objects', exact:true }).click()
  await expect(page.getByLabel('Suggestions database')).toHaveValue('test')

  await page.getByLabel('Active workspace', { exact:true }).selectOption('project:other')
  await expect(page.getByLabel('Active workspace', { exact:true })).toHaveValue('project:other')
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
  await expect(page.getByRole('checkbox', { name:'Testing QA' })).not.toBeChecked()
  await expect(page.locator('.query-connection-default')).toHaveCount(0)
})

test('clearing the default returns new Query sessions to the first connection', async ({ page }) => {
  const { values } = await setup(page, { query:{ defaultConnections:{ 'project:test-project':'test' } } })
  await page.goto('/#query')
  await expect(page.getByRole('checkbox', { name:'Testing QA' })).toBeChecked()
  await page.getByRole('button', { name:'Clear default', exact:true }).click()
  await expect.poll(() => values.get('sql')?.value.query.defaultConnections).toEqual({})
  await page.reload()
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
  await expect(page.getByRole('checkbox', { name:'Testing QA' })).not.toBeChecked()
})

test('a default connection that no longer exists falls back to the first connection', async ({ page }) => {
  await setup(page, { query:{ defaultConnections:{ 'project:test-project':'removed' } } })
  await page.goto('/#query')
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
  await expect(page.locator('.query-connection-default')).toHaveCount(0)
})

test('a default that could not be saved is reported instead of silently lost', async ({ page }) => {
  await setup(page)
  await page.route('**/api/account/preferences/sql', route => route.request().method() === 'PUT'
    ? route.fulfill({ status:409, json:{ message:'Preferences changed in another session. Reload before saving.' } })
    : route.fallback())
  await page.goto('/#query')
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
  await page.getByRole('button', { name:'Make default', exact:true }).click()
  await expect(page.getByRole('alert').filter({ hasText:'Preferences changed in another session' })).toBeVisible()
})

test('settings choose the default connection and how new Query sessions start', async ({ page }) => {
  const { values } = await setup(page)
  await page.goto('/#settings')
  await page.getByRole('tab', { name:'SQL editor', exact:true }).click()
  const connection = page.getByLabel('Default connection in Test project')
  await expect(connection).toHaveValue('')
  await connection.selectOption('test')
  await page.getByLabel('Wrap long lines in the SQL editor').check()
  await page.getByLabel(/Keep my last 100 queries/).check()
  await expect.poll(() => values.get('sql')?.value.query).toEqual({ wordWrap:true, keepHistory:true, defaultConnections:{ 'project:test-project':'test' } })

  await page.getByRole('button', { name:'Query', exact:true }).click()
  await expect(page.getByRole('checkbox', { name:'Testing QA' })).toBeChecked()
  await expect(page.getByRole('button', { name:'Word wrap', exact:true })).toHaveAttribute('aria-pressed', 'true')
  await expect(page.getByLabel('Keep SQL history')).toBeChecked()

  // The toolbar toggles change this session only.
  await page.getByRole('button', { name:'Word wrap', exact:true }).click()
  await expect(page.getByRole('button', { name:'Word wrap', exact:true })).toHaveAttribute('aria-pressed', 'false')
  expect(values.get('sql')?.value.query.wordWrap).toBe(true)
  await page.reload()
  await expect(page.getByRole('button', { name:'Word wrap', exact:true })).toHaveAttribute('aria-pressed', 'true')

  await page.getByRole('button', { name:'Settings', exact:true }).click()
  await page.getByRole('tab', { name:'SQL editor', exact:true }).click()
  await page.getByLabel('Default connection in Test project').selectOption('')
  await expect.poll(() => values.get('sql')?.value.query.defaultConnections).toEqual({})
})

test('the start page opens when the address names no page, and a bookmarked page still wins', async ({ page }) => {
  const { values } = await setup(page)
  await page.goto('/#settings')
  await page.getByLabel('Start page').selectOption('query')
  await expect.poll(() => values.get('app')?.value).toEqual({ startPage:'query', defaultWorkspace:'' })

  await page.goto('/')
  await page.reload()
  await expect(page.getByRole('main')).toHaveAccessibleName('Query')
  await page.goto('/#history')
  await page.reload()
  await expect(page.getByRole('main')).toHaveAccessibleName('History')
})

test('an unknown saved start page opens the connections page', async ({ page }) => {
  await setup(page, null, { app:{ startPage:'retired-page', defaultWorkspace:'' } })
  await page.goto('/')
  await expect(page.getByRole('main')).toHaveAccessibleName('Available Connections')
})

test('the default workspace opens after sign-in', async ({ page }) => {
  const { values, sessionRequests } = await setup(page)
  await page.goto('/#settings')
  await expect(page.getByLabel('Active workspace', { exact:true })).toHaveValue('project:test-project')
  await page.getByLabel('Default workspace').selectOption('project:other')
  await expect.poll(() => values.get('app')?.value).toEqual({ startPage:'targets', defaultWorkspace:'project:other' })

  sessionRequests.length = 0
  await page.reload()
  await expect(page.getByLabel('Active workspace', { exact:true })).toHaveValue('project:other')
  expect(sessionRequests).toEqual([undefined, 'project:other'])
  await expect(page.getByLabel('Default workspace')).toHaveValue('project:other')
})

test('a default workspace the user can no longer reach is ignored', async ({ page }) => {
  const { sessionRequests } = await setup(page, null, { app:{ startPage:'targets', defaultWorkspace:'project:gone' } })
  await page.goto('/#settings')
  await expect(page.getByLabel('Active workspace', { exact:true })).toHaveValue('project:test-project')
  expect(sessionRequests).toEqual([undefined])
  await expect(page.getByLabel('Default workspace')).toHaveValue('')
})
