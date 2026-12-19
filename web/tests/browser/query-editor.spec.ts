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

for (const engine of ['postgresql', 'mysql'] as const) {
  test(`${engine} explorer uses the selected dialect for object and relationship scripts`, async ({page}) => {
    const name = engine === 'postgresql' ? 'PostgreSQL' : 'MySQL'
    const quote = engine === 'postgresql' ? '"' : '`'
    const table = `${quote}sales${quote}.${quote}orders${quote}`
    await page.route('**/api/targets',route=>route.fulfill({ json:[
      {id:'dev',name:'Development',tags:['DEV'],engine:'sqlserver'},
      {id:'native',name:'Inventory',tags:[],engine},
    ] }))
    await page.route('**/api/explorer/targets/native/catalog', route => route.fulfill({ json:{
      engine, tables:[{schema:'sales',name:'orders',columnCount:1}], views:[], routines:[],
    } }))
    await page.route('**/api/explorer/targets/native/objects/sales/orders', route => route.fulfill({ json:{
      columns:[{ordinal:1,name:'customer',type:'int',isNullable:false}],
    } }))
    await page.route('**/api/explorer/targets/native/relationships', route => route.fulfill({ json:[{
      foreignKeyName:'customer_fk', fromSchema:'sales', fromTable:'orders', fromColumn:'customer',
      toSchema:'sales', toTable:'customers', toColumn:'id', isDisabled:false,
    }] }))
    await page.reload()
    await page.getByRole('checkbox',{name:'Inventory'}).check()
    await expect(page.getByText('Select connections for a single database engine.')).toBeVisible()
    await expect(page.locator('.query-run')).toBeDisabled()
    await page.getByRole('checkbox',{name:'Development DEV'}).uncheck()
    await expect(page.getByRole('button',{name:'Compare mode'})).toBeEnabled()
    await expect(page.locator('.query-editor-status')).toContainText(name)
    await page.getByRole('button',{name:'Browse objects for Inventory'}).click()
    await expect(page.getByLabel('Suggestions database')).toHaveValue('native')
    await page.getByRole('button',{name:'Actions for sales.orders'}).click()
    await page.getByRole('menuitem',{name:'Select top 1000 rows'}).click()
    await expect(page.getByRole('tab',{name:/Query-2\.sql/})).toHaveAttribute('aria-selected', 'true')
    const request = page.waitForRequest(r => r.url().endsWith('/api/queries'))
    await page.locator('.query-run').click()
    expect((await request).postDataJSON()).toMatchObject({
      targetIds:['native'], sql:`SELECT\n    ${quote}customer${quote}\nFROM ${table}\nLIMIT 1000;\n`,
    })
    await page.getByRole('button',{name:/Foreign keys/}).click()
    await page.getByRole('button',{name:/customer_fk/}).click()
    await expect(page.getByRole('tab',{name:/Query-3\.sql/})).toHaveAttribute('aria-selected', 'true')
    await expect(page.locator('.view-lines')).toContainText(`src.${quote}customer${quote} = ref.${quote}id${quote}`)
  })
}
