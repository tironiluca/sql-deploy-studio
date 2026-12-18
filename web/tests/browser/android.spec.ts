import { test, expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test.use({ viewport:{ width:390, height:844 }, isMobile:true, hasTouch:true })
const userId = 'c03ac2c1-8c63-487f-b031-330aa712af10'

test.beforeEach(async ({page}) => {
  await page.route('**/api/**', route => {
    if (new URL(route.request().url()).pathname === '/api/targets')
      return route.fulfill({ json:[{ id:'dev', name:'Development', tags:['DEV'], connectionStringMasked:'Server=dev' }] })
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page)
  await page.route('**/api/workspace/session', route => route.fulfill({json:{
    userId, name:'Tester', workspaceId:'project:test', isAdministrator:false, browserSession:true, directorySharingAvailable:false,
    workspaces:[{id:'project:test',name:'Test project',permissions:'All'}],
  }}))
})

test('touch SQL keeps the selection across tabs and sends only that statement', async ({page}) => {
  await page.goto('/#query')
  const editor = page.getByRole('textbox',{name:'SQL query editor'})
  await expect(editor).toHaveAttribute('autocapitalize','none')
  await expect(page.locator('.monaco-editor')).toHaveCount(0)
  await page.getByRole('button',{name:'Change connections'}).tap()
  await expect(page.getByRole('checkbox',{name:'Development DEV'})).toBeChecked()
  await page.getByRole('button',{name:'Done',exact:true}).tap()
  await editor.fill('SELECT 1;\nSELECT 2;')
  await page.getByRole('button',{name:'More tools'}).tap()
  await page.getByRole('button',{name:'Find',exact:true}).tap()
  await page.getByLabel('Find in query').fill('SELECT 2;')
  await page.getByRole('button',{name:'Next',exact:true}).tap()
  await page.getByRole('button',{name:'Fewer tools'}).tap()
  const run = page.getByRole('button',{name:/Run selection/})
  await expect(run).toBeEnabled()
  await page.getByRole('button',{name:'New SQL query'}).tap()
  await page.getByRole('tab',{name:/Query-1.sql/}).tap()
  await expect(editor).toHaveValue('SELECT 1;\nSELECT 2;')
  await expect(run).toBeEnabled()
  const request = page.waitForRequest(r => r.url().endsWith('/api/queries'))
  await run.tap()
  expect((await request).postDataJSON()).toMatchObject({sql:'SELECT 2;',targetIds:['dev']})
  expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(390)
})

test('hosted accounts use IDs for project sharing and sign out from the drawer', async ({page}) => {
  await page.goto('/#settings')
  await page.getByRole('tab',{name:'Projects and sharing',exact:true}).tap()
  await expect(page.getByText(userId)).toBeVisible()
  await expect(page.getByLabel('Share at creation')).toHaveCount(0)
  await expect(page.getByLabel(/Windows approver groups/)).toHaveCount(0)
  const member = 'fd026dbb-5202-418b-90cd-82912991580f'
  await page.getByLabel('SQL Deploy user ID').fill(member)
  const grant = page.waitForRequest(r => r.url().endsWith('/api/workspace/members') && r.method() === 'PUT')
  await page.getByRole('button',{name:'Save member'}).tap()
  expect((await grant).postDataJSON()).toEqual({userName:member,role:'Viewer'})
  await page.route('**/auth/sign-out', route => route.fulfill({body:'Signed out'}))
  await page.getByRole('button',{name:'Open navigation'}).tap()
  const logout = page.waitForRequest('**/auth/sign-out')
  await page.getByRole('button',{name:'Sign out'}).tap()
  expect((await logout).method()).toBe('POST')
})

test('an expired session removes the workspace and offers sign-in', async ({page}) => {
  await page.route('**/api/queries', route => route.fulfill({status:401,headers:{'X-SqlDeploy-SignIn':'required'}}))
  await page.goto('/#query')
  await page.getByLabel('SQL query editor').fill('SELECT 1')
  await page.getByRole('button',{name:/Run query/}).tap()
  await expect(page.getByRole('link',{name:'Sign in again'})).toHaveAttribute('href','/auth/login')
  await expect(page.getByLabel('SQL query editor')).toHaveCount(0)
})

for (const engine of ['postgresql','mysql']) {
  test(`touch editor formats and submits ${engine} SQL with its write warning visible`, async ({page}) => {
    await page.route('**/api/targets', route => route.fulfill({json:[{id:engine, engine, name:'Sandbox', tags:[]}]}))
    await page.goto('/#query')
    const editor = page.getByLabel('SQL query editor')
    await editor.fill('select 1 from sample')
    await expect(page.getByText(/Native SQL can commit changes/)).toBeVisible()
    await page.getByRole('button',{name:'More tools'}).tap()
    await page.getByRole('button',{name:'Format SQL'}).tap()
    await expect(editor).toHaveValue(/select\s+1\s+from\s+sample/i)
    const request = page.waitForRequest(r => r.url().endsWith('/api/queries'))
    await page.getByRole('button',{name:/Run query/}).tap()
    expect((await request).postDataJSON()).toMatchObject({sql:await editor.inputValue(),targetIds:[engine]})
    expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(390)
  })
}
