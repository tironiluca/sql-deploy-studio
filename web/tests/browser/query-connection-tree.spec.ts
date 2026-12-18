import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = [
  { id:'east', name:'EAST PROD', folder:'EAST PROD', database:'APP_EAST', headerColor:'#b06791' },
  { id:'east-ro', name:'EAST_PROD (RO)', folder:'EAST PROD', database:'APP_EAST', headerColor:'#b06791' },
  { id:'north', name:'NORTH PROD', folder:'NORTH PROD', database:'APP_NORTH', headerColor:'#b97e61' },
  { id:'reporting', name:'REPORTING', folder:'WEST PROD', database:'Reporting', headerColor:'#6975c5' },
  { id:'west', name:'WEST PROD', folder:'WEST PROD', database:'APP_WEST', headerColor:'#6975c5' },
].map(({ database, headerColor, ...target }) => ({ ...target, tags:['PROD'], connectionStringMasked:'********',
  connectionContext:{ entryId:target.id, server:`sql-${target.folder.slice(0, 3).toLowerCase()}`, database, headerColor, profileName:'Personal' },
}))

const catalog = {
  tables:['__schema_migrations', 'InboundMessages', 'DatabaseErrors', 'DatabaseLogs', 'DatabaseUpdates'].map(name => ({ schema:'dbo', name, columnCount:2 })),
  views:[{ schema:'dbo', name:'ActiveMessages', columnCount:2 }],
  routines:[{ schema:'dbo', name:'MessageCount', type:'scalarFunction' }],
}

async function setup(page:Page) {
  await mockWorkspaceApi(page)
  await page.route('**/api/targets', route => route.fulfill({ json:targets }))
  await page.route('**/api/explorer/**/catalog', route => route.fulfill({ json:catalog }))
  await page.route('**/api/explorer/**/objects/**', route => route.fulfill({ json:{ columns:[
    { ordinal:1, name:'Id', type:'int', isNullable:false },
    { ordinal:2, name:'Message', type:'nvarchar(100)', isNullable:true },
  ] } }))
  await page.goto('/#query')
  await expect(page.getByRole('checkbox', { name:'EAST PROD PROD', exact:true })).toBeChecked()
  await expect(page.locator('.monaco-editor')).toBeVisible()
}

test('connection tree browses database objects inline without changing execution targets', async ({ page }, testInfo) => {
  await setup(page)
  const connections = page.locator('#query-connections-panel')
  await page.getByRole('button', { name:'Expand WEST PROD', exact:true }).click()
  await expect(connections.getByText('Databases', { exact:true })).toBeVisible()
  const expandDatabase = page.getByRole('button', { name:'Expand database APP_WEST for WEST PROD', exact:true })
  await expect(expandDatabase).toBeVisible()
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toHaveCount(0)
  await expandDatabase.click()
  const tables = connections.getByRole('button', { name:/^Tables/ })
  await expect(tables).toHaveAttribute('aria-expanded', 'false')
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toHaveCount(0)
  await tables.click()
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toBeVisible()
  await expect(page.getByRole('tab', { name:/^Connections/ })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('EAST PROD')
  await expect(page.getByRole('region', { name:'Query execution connections' })).not.toContainText('WEST PROD')
  await expect(page.getByRole('checkbox', { name:'WEST PROD PROD', exact:true })).not.toBeChecked()

  await connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true }).click()
  await expect(connections.getByRole('button', { name:'Id int', exact:true })).toBeVisible()
  await connections.getByRole('button', { name:'Id int', exact:true }).click()
  await expect(page.locator('.monaco-editor .view-lines')).toContainText('[Id]')
  await page.screenshot({ path:testInfo.outputPath('connection-tree-desktop.png') })
  await page.locator('.query-sidebar').screenshot({ path:testInfo.outputPath('connection-tree-sidebar.png') })

  await page.getByRole('tab', { name:'Objects', exact:true }).click()
  await expect(page.getByLabel('Suggestions database')).toHaveValue('west')
  await page.getByRole('tab', { name:/^Connections/ }).click()
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toHaveAttribute('aria-expanded', 'true')

  await page.setViewportSize({ width:390, height:844 })
  await expect(page.getByRole('button', { name:'Collapse database APP_WEST for WEST PROD', exact:true })).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true)
  expect(await page.locator('.query-object-list-embedded').evaluate(list => list.scrollHeight <= list.clientHeight + 1)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('connection-tree-mobile.png'), fullPage:true })

  await page.getByRole('button', { name:'Collapse all connections', exact:true }).click()
  await expect(connections.getByText('Databases', { exact:true })).toHaveCount(0)
  await expect(page.getByRole('checkbox', { name:'EAST PROD PROD', exact:true })).toBeChecked()
})

test('inline metadata errors can be refreshed and switching databases retains execution selection', async ({ page }) => {
  await setup(page)
  let fail = true
  await page.route('**/api/explorer/**/west/catalog', route => fail
    ? route.fulfill({ status:403, json:{ message:'Metadata access denied.' } })
    : route.fulfill({ json:catalog }))
  await page.getByRole('button', { name:'Expand WEST PROD', exact:true }).click()
  await page.getByRole('button', { name:'Expand database APP_WEST for WEST PROD', exact:true }).click()
  const connections = page.locator('#query-connections-panel')
  await expect(connections.getByRole('alert')).toContainText('Metadata access denied.')
  fail = false
  await page.getByRole('button', { name:'Refresh database objects for WEST PROD', exact:true }).click()
  await connections.getByRole('button', { name:/^Tables/ }).click()
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toBeVisible()
  await expect(connections.getByRole('alert')).toHaveCount(0)
  await page.getByRole('button', { name:'Expand NORTH PROD', exact:true }).click()
  await page.getByRole('button', { name:'Expand database APP_NORTH for NORTH PROD', exact:true }).click()
  await expect(page.getByRole('button', { name:'Expand database APP_WEST for WEST PROD', exact:true })).toHaveAttribute('aria-expanded', 'false')
  await expect(connections.getByRole('button', { name:/^Tables/ })).toHaveAttribute('aria-expanded', 'false')
  await connections.getByRole('button', { name:/^Tables/ }).click()
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toBeVisible()
  await expect(page.getByRole('checkbox', { name:'EAST PROD PROD', exact:true })).toBeChecked()
  await expect(page.getByRole('checkbox', { name:'NORTH PROD PROD', exact:true })).not.toBeChecked()
})

test('each connection keeps its own open groups and object while browsing another connection', async ({ page }) => {
  await setup(page)
  const connections = page.locator('#query-connections-panel')
  const database = (name:string, connection:string) => page.getByRole('button', { name:new RegExp(`^(Expand|Collapse) database ${name} for ${connection}$`) })
  const tables = connections.getByRole('button', { name:/^Tables/ })
  await page.getByRole('button', { name:'Expand WEST PROD', exact:true }).click()
  await page.getByRole('button', { name:'Expand NORTH PROD', exact:true }).click()

  await database('APP_WEST', 'WEST PROD').click()
  await expect(tables).toHaveAttribute('aria-expanded', 'false')
  await tables.click()
  await connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true }).click()
  await expect(connections.getByRole('button', { name:'Id int', exact:true })).toBeVisible()

  await database('APP_NORTH', 'NORTH PROD').click()
  await expect(database('APP_WEST', 'WEST PROD')).toHaveAttribute('aria-expanded', 'false')
  await expect(tables).toHaveAttribute('aria-expanded', 'false')
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toHaveCount(0)

  await database('APP_WEST', 'WEST PROD').click()
  await expect(tables).toHaveAttribute('aria-expanded', 'true')
  await expect(connections.getByRole('button', { name:'dbo.DatabaseErrors', exact:true })).toHaveAttribute('aria-expanded', 'true')
  await expect(connections.getByRole('button', { name:'Id int', exact:true })).toBeVisible()

  await page.getByRole('button', { name:'Refresh database objects for WEST PROD', exact:true }).click()
  await expect(tables).toHaveAttribute('aria-expanded', 'true')
  await expect(connections.getByRole('button', { name:'Id int', exact:true })).toBeVisible()
})
