import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = [
  { id:'dev', name:'DEV', folder:'Shop', database:'ShopDev' },
  { id:'qa', name:'QA', folder:'Shop', database:'ShopQa' },
].map(({ database, ...target }) => ({ ...target, tags:[], connectionStringMasked:'********',
  connectionContext:{ entryId:target.id, server:'sql-shop', database, headerColor:'#6975c5', profileName:'Personal' } }))

const catalog = {
  tables:[{ schema:'dbo', name:'Orders', columnCount:2 }],
  views:[{ schema:'dbo', name:'ActiveOrders' }],
  routines:[
    { schema:'dbo', name:'PurgeOrders', type:'procedure' },
    { schema:'dbo', name:'OrderCount', type:'scalarFunction' },
    { schema:'dbo', name:'GetOrders', type:'tableFunction' },
  ],
  userDefinedTypes:[
    { schema:'dbo', name:'Email', type:'userDefinedType', baseType:'nvarchar(200)', isNullable:false },
    { schema:'dbo', name:'OrderIds', type:'tableType', baseType:null, isNullable:false },
  ],
  synonyms:[{ schema:'dbo', name:'RemoteOrders', baseObjectName:'[Other].[dbo].[Orders]' }],
}
const scriptFor = (action:string) => `SET ANSI_NULLS ON;\nGO\n${action.toUpperCase()} PROCEDURE [dbo].[PurgeOrders]\nAS\n    SELECT 1;\nGO\n`
const column = (ordinal:number, name:string, type:string, isNullable:boolean, isIdentity = false) =>
  ({ ordinal, name, type, isNullable, isIdentity, isComputed:false, isGeneratedAlways:false })
const parameter = (ordinal:number, name:string | null, type:string, isOutput = false) => ({ ordinal, name, type, isOutput })
const details:Record<string, { columns?:object[], parameters?:object[] }> = {
  Orders:{ columns:[column(1, 'Id', 'int', false, true), column(2, 'Customer', 'nvarchar(50)', true), column(3, 'Total', 'decimal(18,2)', false)] },
  ActiveOrders:{ columns:[column(1, 'Id', 'int', false)] },
  PurgeOrders:{ parameters:[parameter(1, '@OlderThanDays', 'int'), parameter(2, '@Removed', 'int', true)] },
  OrderCount:{ parameters:[parameter(0, null, 'int'), parameter(1, '@Status', 'nvarchar(20)')] },
  GetOrders:{ columns:[column(1, 'OrderId', 'int', false)], parameters:[parameter(1, '@CustomerId', 'int')] },
}

async function setup(page:Page) {
  const scriptRequests:string[] = []
  await mockWorkspaceApi(page)
  await page.route('**/api/targets', route => route.fulfill({ json:targets }))
  await page.route('**/api/explorer/**/catalog', route => route.fulfill({ json:catalog }))
  await page.route(/\/api\/explorer\/targets\/[^/]+\/objects\/dbo\/[^/?]+$/, route => {
    const name = new URL(route.request().url()).pathname.split('/').at(-1)!
    return route.fulfill({ json:{ schema:'dbo', name, columns:[], parameters:[], ...details[name] } })
  })
  await page.route(/\/api\/explorer\/targets\/[^/]+\/objects\/[^/]+\/[^/]+\/script\?/, route => {
    const url = new URL(route.request().url())
    scriptRequests.push(`${url.pathname.split('/')[4]} ${url.pathname.split('/').at(-2)} ${url.searchParams.get('action')}`)
    return route.fulfill({ json:{ schema:'dbo', name:url.pathname.split('/').at(-2), type:'procedure', script:scriptFor(url.searchParams.get('action')!) } })
  })
  await page.goto('/#query')
  await expect(page.locator('.monaco-editor')).toBeVisible()
  await page.getByRole('tab', { name:'Objects', exact:true }).click()
  await expect(page.getByRole('button', { name:'dbo.PurgeOrders', exact:true })).toBeVisible()
  return scriptRequests
}

const editorText = (page:Page) => page.locator('.monaco-editor .view-lines')
const documentTabs = (page:Page) => page.getByRole('tablist', { name:'SQL documents' }).getByRole('tab')

test('the object tree separates every kind of object', async ({ page }) => {
  await setup(page)
  const objects = page.locator('#query-objects-panel')
  for (const group of ['Tables', 'Views', 'Stored procedures', 'Scalar functions', 'Table-valued functions', 'User-defined data types', 'User-defined table types', 'Synonyms'])
    await expect(objects.getByRole('button', { name:new RegExp(`^${group}`) })).toBeVisible()
})

test('right-clicking a procedure scripts it into a new tab that runs on the browsed connection', async ({ page }, testInfo) => {
  const requests = await setup(page)
  await page.getByLabel('Suggestions database').selectOption('qa')
  await expect(page.getByRole('button', { name:'dbo.PurgeOrders', exact:true })).toBeVisible()
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('DEV')

  await page.getByRole('button', { name:'dbo.PurgeOrders', exact:true }).click({ button:'right' })
  const menu = page.getByRole('menu', { name:'dbo.PurgeOrders actions' })
  await expect(menu.getByRole('menuitem')).toHaveText(['Script as EXECUTE', 'Script as CREATE', 'Script as ALTER', 'Script as CREATE OR ALTER', 'Script as DROP', 'Copy name'])
  await expect(menu.getByRole('separator')).toHaveCount(2)
  await expect(menu.getByRole('menuitem').first()).toBeFocused()
  await page.screenshot({ path:testInfo.outputPath('object-menu-desktop.png') })
  await menu.getByRole('menuitem', { name:'Script as ALTER', exact:true }).click()

  await expect(menu).toHaveCount(0)
  await expect(documentTabs(page)).toHaveCount(2)
  await expect(page.getByRole('tab', { name:/Query-2\.sql/ })).toHaveAttribute('aria-selected', 'true')
  await expect(editorText(page)).toContainText('ALTER PROCEDURE [dbo].[PurgeOrders]')
  expect(requests).toEqual(['qa PurgeOrders alter'])
  const execution = page.getByRole('region', { name:'Query execution connections' })
  await expect(execution).toContainText('QA')
  await expect(execution).not.toContainText('DEV')
  await page.getByRole('tab', { name:/Query-1\.sql/ }).click()
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('DEV')
})

test('functions and views offer the same four scripts and the server only sees the three that need a definition', async ({ page }) => {
  const requests = await setup(page)
  for (const name of ['dbo.OrderCount', 'dbo.GetOrders', 'dbo.ActiveOrders']) {
    await page.getByRole('button', { name, exact:true }).click({ button:'right' })
    await expect(page.getByRole('menu', { name:`${name} actions` }).getByRole('menuitem').filter({ hasText:/^Script as (CREATE|ALTER|DROP)/ })).toHaveCount(4)
    await page.keyboard.press('Escape')
  }
  await page.getByRole('button', { name:'dbo.GetOrders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as CREATE OR ALTER', exact:true }).click()
  await page.getByRole('button', { name:'dbo.GetOrders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as DROP', exact:true }).click()
  await expect(editorText(page)).toContainText('DROP FUNCTION [dbo].[GetOrders];')
  expect(requests).toEqual(['dev GetOrders createOrAlter'])
})

test('tables, data types and synonyms can only be dropped, without asking the server for a definition', async ({ page }) => {
  const requests = await setup(page)
  const cases = [['dbo.Orders', 'DROP TABLE [dbo].[Orders];'], ['dbo.Email', 'DROP TYPE [dbo].[Email];'],
    ['dbo.OrderIds', 'DROP TYPE [dbo].[OrderIds];'], ['dbo.RemoteOrders', 'DROP SYNONYM [dbo].[RemoteOrders];']]
  for (const [index, [name, script]] of cases.entries()) {
    await page.getByRole('tab', { name:'Objects', exact:true }).click()
    await page.getByRole('button', { name, exact:true }).click({ button:'right' })
    const items = page.getByRole('menu', { name:`${name} actions` }).getByRole('menuitem')
    await expect(items.filter({ hasText:/^Script as/ }).filter({ hasNotText:/^Script as (DROP|INSERT|UPDATE|DELETE)$/ })).toHaveCount(0)
    await expect(items.filter({ hasText:'Script as DROP' })).toHaveCount(1)
    await page.getByRole('menuitem', { name:'Script as DROP', exact:true }).click()
    await expect(documentTabs(page)).toHaveCount(index + 2)
    await expect(editorText(page)).toContainText(script)
  }
  expect(requests).toEqual([])
})

test('a table offers a top-rows query and INSERT, UPDATE and DELETE templates built from its columns', async ({ page }) => {
  await setup(page)
  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  const menu = page.getByRole('menu', { name:'dbo.Orders actions' })
  await expect(menu.getByRole('menuitem')).toHaveText(['Select top 1000 rows', 'Script as INSERT', 'Script as UPDATE', 'Script as DELETE', 'Script as DROP', 'Copy name'])
  await expect(menu.getByRole('separator')).toHaveCount(2)

  await menu.getByRole('menuitem', { name:'Select top 1000 rows', exact:true }).click()
  await expect(documentTabs(page)).toHaveCount(2)
  await expect(editorText(page)).toContainText('SELECT TOP (1000)')
  for (const text of ['[Id]', '[Customer]', '[Total]', 'FROM [dbo].[Orders];']) await expect(editorText(page)).toContainText(text)

  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as INSERT', exact:true }).click()
  await expect(documentTabs(page)).toHaveCount(3)
  await expect(editorText(page)).toContainText('INSERT INTO [dbo].[Orders]')
  await expect(editorText(page)).toContainText('NULL, -- nvarchar(50) NULL')
  await expect(editorText(page)).toContainText('NULL -- decimal(18,2) NOT NULL')
  await expect(editorText(page)).not.toContainText('[Id]')

  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as UPDATE', exact:true }).click()
  await expect(editorText(page)).toContainText('UPDATE [dbo].[Orders]')
  await expect(editorText(page)).toContainText('[Customer] = NULL, -- nvarchar(50) NULL')
  await expect(editorText(page)).toContainText('WHERE <condition>;')
  await expect(editorText(page)).not.toContainText('[Id] =')

  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as DELETE', exact:true }).click()
  await expect(documentTabs(page)).toHaveCount(5)
  await expect(editorText(page)).toContainText('DELETE FROM [dbo].[Orders]')
  await expect(editorText(page)).toContainText('WHERE <condition>;')
})

test('a view offers a top-rows query', async ({ page }) => {
  await setup(page)
  await page.getByRole('button', { name:'dbo.ActiveOrders', exact:true }).click({ button:'right' })
  await expect(page.getByRole('menu', { name:'dbo.ActiveOrders actions' }).getByRole('menuitem').first()).toHaveText('Select top 1000 rows')
  await page.getByRole('menuitem', { name:'Select top 1000 rows', exact:true }).click()
  await expect(editorText(page)).toContainText('FROM [dbo].[ActiveOrders];')
})

test('procedures script an EXECUTE call and functions a SELECT with their arguments', async ({ page }) => {
  await setup(page)
  await page.getByRole('button', { name:'dbo.PurgeOrders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as EXECUTE', exact:true }).click()
  await expect(documentTabs(page)).toHaveCount(2)
  for (const text of ['DECLARE @OlderThanDays int = NULL;', 'DECLARE @Removed int = NULL;', 'EXEC [dbo].[PurgeOrders]', '@OlderThanDays = @OlderThanDays,', '@Removed = @Removed OUTPUT;'])
    await expect(editorText(page)).toContainText(text)

  await page.getByRole('button', { name:'dbo.OrderCount', exact:true }).click({ button:'right' })
  await expect(page.getByRole('menu', { name:'dbo.OrderCount actions' }).getByRole('menuitem').first()).toHaveText('Script as SELECT')
  await page.getByRole('menuitem', { name:'Script as SELECT', exact:true }).click()
  await expect(editorText(page)).toContainText('SELECT [dbo].[OrderCount](@Status) AS [Result];')
  await expect(editorText(page)).not.toContainText('@0')

  await page.getByRole('button', { name:'dbo.GetOrders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as SELECT', exact:true }).click()
  await expect(documentTabs(page)).toHaveCount(4)
  await expect(editorText(page)).toContainText('FROM [dbo].[GetOrders](@CustomerId);')
})

test('Copy name puts the quoted, schema-qualified name on the clipboard without opening a tab', async ({ page, context }) => {
  await context.grantPermissions(['clipboard-read', 'clipboard-write'])
  await setup(page)
  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Copy name', exact:true }).click()
  await expect(page.getByRole('status').filter({ hasText:'Copied [dbo].[Orders].' })).toBeVisible()
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe('[dbo].[Orders]')
  await expect(documentTabs(page)).toHaveCount(1)
  await expect(page.getByRole('status').filter({ hasText:'Copied' })).toHaveCount(0)
})

test('Copy name reports when the clipboard is unavailable', async ({ page }) => {
  await setup(page)
  await page.evaluate(() => Object.defineProperty(navigator, 'clipboard', { value:{ writeText:() => Promise.reject(new Error('denied')) }, configurable:true }))
  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Copy name', exact:true }).click()
  await expect(page.getByRole('alert').filter({ hasText:'Could not copy dbo.Orders to the clipboard.' })).toBeVisible()
  await expect(documentTabs(page)).toHaveCount(1)
})

test('a template that needs columns the server will not return reports the reason and opens no tab', async ({ page }) => {
  await setup(page)
  await page.route(/\/objects\/dbo\/Orders$/, route => route.fulfill({ status:400, json:{ message:'The metadata could not be read.' } }))
  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Select top 1000 rows', exact:true }).click()
  await expect(page.getByRole('alert').filter({ hasText:'The metadata could not be read.' }).first()).toBeVisible()
  await expect(documentTabs(page)).toHaveCount(1)
  await page.getByRole('button', { name:'dbo.Orders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as DELETE', exact:true }).click()
  await expect(documentTabs(page)).toHaveCount(2)
})

test('category headers offer a template for a new object', async ({ page }) => {
  await setup(page)
  const expected:Record<string, [string, string]> = {
    'Stored procedures':['New stored procedure', 'CREATE PROCEDURE [dbo].[NewProcedure]'],
    'Table-valued functions':['New table-valued function', 'CREATE FUNCTION [dbo].[NewTableFunction]'],
    'User-defined table types':['New table type', 'CREATE TYPE [dbo].[NewTableType] AS TABLE'],
    'Synonyms':['New synonym', 'CREATE SYNONYM [dbo].[NewSynonym]'],
  }
  let tabs = 1
  for (const [group, [item, script]] of Object.entries(expected)) {
    await page.getByRole('tab', { name:'Objects', exact:true }).click()
    await page.getByRole('button', { name:new RegExp(`^${group}`) }).click({ button:'right' })
    await expect(page.getByRole('menu', { name:`${group} actions` }).getByRole('menuitem')).toHaveText([item])
    await page.getByRole('menuitem', { name:item, exact:true }).click()
    await expect(documentTabs(page)).toHaveCount(++tabs)
    await expect(editorText(page)).toContainText(script)
  }
})

test('the actions button and keyboard reach the menu, which closes on Escape and returns focus', async ({ page }) => {
  await setup(page)
  const toggle = page.getByRole('button', { name:'dbo.PurgeOrders', exact:true })
  await toggle.focus()
  await page.keyboard.press('Shift+F10')
  const menu = page.getByRole('menu', { name:'dbo.PurgeOrders actions' })
  await expect(menu).toBeVisible()
  const items = menu.getByRole('menuitem')
  await expect(items.nth(0)).toBeFocused()
  await page.keyboard.press('ArrowDown'); await expect(items.nth(1)).toBeFocused()
  await page.keyboard.press('End'); await expect(items.nth(5)).toBeFocused()
  await page.keyboard.press('ArrowDown'); await expect(items.nth(0)).toBeFocused()
  await page.keyboard.press('ArrowUp'); await expect(items.nth(5)).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(menu).toHaveCount(0)
  await expect(toggle).toBeFocused()
  await expect(documentTabs(page)).toHaveCount(1)

  const actions = page.getByRole('button', { name:'Actions for dbo.PurgeOrders', exact:true })
  await actions.click()
  await expect(menu).toBeVisible()
  await expect(actions).toHaveAttribute('aria-haspopup', 'menu')
  await page.getByRole('searchbox', { name:'Filter database objects' }).click()
  await expect(menu).toHaveCount(0)
})

test('a script that cannot be produced reports the reason and opens no tab', async ({ page }) => {
  const requests = await setup(page)
  await page.route(/\/objects\/dbo\/PurgeOrders\/script\?/, route => route.fulfill({ status:400, json:{ message:'Database scripting failed: The object definition is unavailable.' } }))
  await page.getByRole('button', { name:'dbo.PurgeOrders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as CREATE', exact:true }).click()
  await expect(page.getByRole('alert').filter({ hasText:'The object definition is unavailable.' })).toBeVisible()
  await expect(documentTabs(page)).toHaveCount(1)
  expect(requests).toEqual([])
  await page.getByRole('button', { name:'dbo.PurgeOrders', exact:true }).click({ button:'right' })
  await page.getByRole('menuitem', { name:'Script as DROP', exact:true }).click()
  await expect(page.getByRole('alert').filter({ hasText:'The object definition is unavailable.' })).toHaveCount(0)
  await expect(documentTabs(page)).toHaveCount(2)
})

test('the menu stays inside a phone-sized viewport', async ({ page }) => {
  await setup(page)
  await page.setViewportSize({ width:390, height:844 })
  const actions = page.getByRole('button', { name:'Actions for dbo.PurgeOrders', exact:true })
  await expect(actions).toBeVisible()
  await actions.click()
  const menu = page.getByRole('menu', { name:'dbo.PurgeOrders actions' })
  await expect(menu).toBeVisible()
  // Browser resize/scroll events queued before opening must not immediately
  // dismiss the menu when the trigger and viewport have not moved.
  await page.evaluate(() => {
    window.dispatchEvent(new Event('resize'))
    document.dispatchEvent(new Event('scroll'))
  })
  await expect(menu).toBeVisible()
  const box = (await menu.boundingBox())!
  expect(box.x).toBeGreaterThanOrEqual(0)
  expect(box.y).toBeGreaterThanOrEqual(0)
  expect(box.x + box.width).toBeLessThanOrEqual(390)
  expect(box.y + box.height).toBeLessThanOrEqual(844)
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true)
})
