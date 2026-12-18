import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test.beforeEach(async ({ page }) => {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json:[{ id:'dev', name:'Development', tags:['DEV'], connectionStringMasked:'Server=dev' }] })
    if (path.endsWith('/catalog')) return route.fulfill({ json:{ tables:[{ schema:'dbo', name:'Users', columnCount:1 }], views:[], routines:[] } })
    if (path === '/api/queries') return route.fulfill({ json:[] })
    return route.fulfill({ json:{} })
  })
  await mockWorkspaceApi(page)
  await page.goto('/#query')
  await expect(page.locator('.monaco-editor')).toBeVisible()
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
})

async function writeSql(page:Page, sql:string) {
  await page.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+a')
  await page.keyboard.insertText(sql)
  await page.keyboard.press('Escape')
}

test('rapid SQL typing preserves the cursor, text, and undo history', async ({ page }) => {
  const prefix = '-- Query draft\n--x'
  const typed = 'abcdefghijklmnopqrstuvwxyz'.repeat(4)
  await writeSql(page, prefix)
  // Moving the cursor separates the draft from the next typing undo group.
  await page.keyboard.press('ArrowLeft')
  await page.keyboard.press('ArrowRight')
  await page.keyboard.type(typed)
  await page.keyboard.press('Escape')
  await expect(page.locator('.query-editor-status')).toContainText(`Ln 2, Col ${4 + typed.length}`)
  await expect(page.locator('.view-lines')).toContainText(typed)

  await page.keyboard.press('Control+z')
  await expect(page.locator('.query-editor-status')).toContainText('Ln 2, Col 4')
  await expect(page.locator('.view-lines')).not.toContainText(typed)
  await page.keyboard.press('Control+y')
  await expect(page.locator('.query-editor-status')).toContainText(`Ln 2, Col ${4 + typed.length}`)
  const request = page.waitForRequest(r => r.url().endsWith('/api/queries'))
  await page.keyboard.press('Control+Enter')
  expect((await request).postDataJSON().sql).toBe(prefix + typed)
})

test('typing while IntelliSense loads and accepting completions keeps the cursor after the SQL', async ({ page }) => {
  let release!:() => void
  const pending = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/explorer/targets/dev/objects/dbo/Users', async route => {
    await pending
    await route.fulfill({ json:{ columns:[{ ordinal:1, name:'DisplayName', type:'nvarchar(100)', isNullable:true }] } })
  })
  try {
    await writeSql(page, 'SELECT *\nFROM dbo.')
    await page.keyboard.press('Control+Space')
    await expect(page.locator('.suggest-widget.visible')).toContainText('Users')
    await page.keyboard.press('Tab')
    await expect(page.locator('.query-editor-status')).toContainText('Ln 2, Col 17')

    const metadataRequest = page.waitForRequest(r => r.url().endsWith('/objects/dbo/Users'))
    await page.keyboard.type(' u WHERE u.')
    await page.keyboard.press('Control+Space')
    await metadataRequest
    await page.keyboard.type('Dis')
    await expect(page.locator('.view-lines')).toContainText('FROM dbo.[Users] u WHERE u.Dis')
    const metadataResponse = page.waitForResponse(r => r.url().endsWith('/objects/dbo/Users'))
    release()
    await metadataResponse
    await page.keyboard.press('Escape')
    await page.keyboard.press('Control+Space')
    await expect(page.locator('.suggest-widget.visible')).toContainText('DisplayName')
    await page.keyboard.press('Tab')
    await page.keyboard.type(' IS NOT NULL;')
    await page.keyboard.press('Escape')

    const sql = 'SELECT *\nFROM dbo.[Users] u WHERE u.[DisplayName] IS NOT NULL;'
    await expect(page.locator('.query-editor-status')).toContainText(`Ln 2, Col ${sql.split('\n')[1].length + 1}`)
    const request = page.waitForRequest(r => r.url().endsWith('/api/queries'))
    await page.keyboard.press('Control+Enter')
    expect((await request).postDataJSON().sql).toBe(sql)
  } finally { release() }
})

test('native SQL rejects mixed selections and skips SQL Server catalog requests',async({page})=>{
  const catalogs:string[]=[]
  await page.route('**/api/targets',route=>route.fulfill({json:[
    {id:'dev',name:'Development',tags:['DEV'],engine:'sqlserver'},
    {id:'pg',name:'Inventory',tags:[],engine:'postgresql'},
  ]}))
  await page.route('**/api/explorer/targets/pg/**',route=>{catalogs.push(route.request().url());return route.fulfill({json:{}})})
  await page.reload()
  await page.getByRole('checkbox',{name:'Inventory'}).check()
  await expect(page.getByText('Select connections for a single database engine.')).toBeVisible()
  await expect(page.locator('.query-run')).toBeDisabled()
  await page.getByRole('checkbox',{name:'Development DEV'}).uncheck()
  await expect(page.getByRole('button',{name:'Compare mode'})).toBeDisabled()
  await expect(page.locator('.query-editor-status')).toContainText('PostgreSQL')
  await writeSql(page,'SELECT current_database()')
  const request=page.waitForRequest(r=>r.url().endsWith('/api/queries'))
  await page.locator('.query-run').click()
  expect((await request).postDataJSON().targetIds).toEqual(['pg'])
  await expect(page.locator('.query-run')).toBeEnabled()
  expect(catalogs).toEqual([])
})
