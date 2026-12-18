import { mockWorkspaceApi } from './workspace-mocks'
import { chooseSide, openPanel } from './schema-compare-helpers'
import { test, expect, type Page } from '@playwright/test'

const ordersKey = 'Table|dbo|Orders'
const usersKey = 'Table|dbo|Users'

async function setup(page:Page, { mismatchedColumns = false, error = '', ignoredNames = false } = {}) {
  const requests:{path:string, body:any}[] = []
  const objects = [
    { key:ordersKey, schema:'dbo', name:'Orders', type:'Table', status:ignoredNames ? 'Identical' : 'Different', canGenerateUpdate:!ignoredNames,
      sourceDefinition:'TABLE [dbo].[Orders]\n[Id] int NOT NULL\n[Code] int NULL', destinationDefinition:'TABLE [dbo].[Orders]\n[Code] int NULL\n[Id] int NOT NULL',
      renameMismatches:[{kind:'PRIMARY KEY', sourceName:'PK_Orders_Dev', destinationName:'PK_Orders_Test', suggestedName:'PK_Orders'}],
      columnOrderMismatch:ignoredNames ? null : {sourceColumns:['Id','Code'], destinationColumns:mismatchedColumns ? ['Id'] : ['Code','Id'], canReorder:!mismatchedColumns,
        reason:mismatchedColumns ? 'Both tables must have the same columns. Resolve missing or extra columns before reordering.' : null} },
    { key:usersKey, schema:'dbo', name:'Users', type:'Table', status:ignoredNames ? 'Identical' : 'Different', canGenerateUpdate:!ignoredNames,
      sourceDefinition:'TABLE [dbo].[Users]', destinationDefinition:'TABLE [dbo].[Users]',
      renameMismatches:[{kind:'UNIQUE', sourceName:'UQ_Users_Dev', destinationName:'UQ_Users_Test', suggestedName:'UQ_Users'}] },
  ]
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/me') return route.fulfill({json:{name:'Tester', canApprove:false}})
    if (path === '/api/targets') return route.fulfill({json:[{id:'dev', name:'Development', tags:[]}, {id:'test', name:'Test', tags:[]}, {id:'qa', name:'QA', tags:[]}]})
    if (path === '/api/schema-compare') return route.fulfill({json:{sourceLabel:'Development', destinationLabel:'Test', objects}})
    if (path.endsWith('/rename-keys-script') || path.endsWith('/reorder-columns-script')) {
      const body = route.request().postDataJSON(); requests.push({path, body})
      if (error) return route.fulfill({status:400, json:{message:error}})
      const reorder = path.endsWith('/reorder-columns-script')
      return route.fulfill({json:{targetSide:body.targetSide, targetLabel:body.targetSide === 'Source' ? 'Development' : 'Test',
        script:reorder ? '-- Reorder columns\nBEGIN TRANSACTION;\nINSERT [dbo].[replacement] ([Id], [Code]) SELECT [Id], [Code] FROM [dbo].[Orders];\nCOMMIT TRANSACTION;' : '-- Rename keys\n' + body.renames.map((item:any) => `EXEC sp_rename N'[dbo].[${body.targetSide === 'Source' ? item.sourceName : item.destinationName}]', N'${item.newName}', N'OBJECT';`).join('\n'),
        objectCount:body.objectKeys.length, changeCount:body.objectKeys.length}})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await expect(page.getByRole('main')).toBeVisible()
  const menu = page.getByRole('button', { name: 'Open navigation' })
  if (await menu.isVisible()) await menu.click()
  await page.getByRole('button', {name:'Schema Compare', exact:true}).click()
  await page.getByRole('button', {name:'Compare schemas'}).click()
  await openPanel(page, /Constraint names/)
  await expect(page.getByRole('region', {name:'Constraint names'})).toBeVisible()
  return requests
}

test('bulk renames every selected matching key on either side and honors table selection', async ({page}) => {
  const requests = await setup(page)
  const proposedName = page.getByLabel('Proposed name for dbo.Orders PK_Orders_Dev', {exact:true})
  await expect(proposedName).toHaveValue('PK_Orders')
  await expect(page.getByLabel('Proposed name for dbo.Users UQ_Users_Dev', {exact:true})).toHaveValue('UQ_Users')
  await proposedName.fill('PK_Orders_Custom')
  await page.getByRole('button', {name:'Rename all selected keys (2)', exact:true}).click()
  await expect(page.getByRole('region', {name:'Key rename script', exact:true})).toContainText('EXEC sp_rename')
  await expect(page.getByRole('region', {name:'Key rename script', exact:true})).toContainText("N'PK_Orders_Custom'")
  const orderProposal = {objectKey:ordersKey, sourceName:'PK_Orders_Dev', destinationName:'PK_Orders_Test', newName:'PK_Orders_Custom'}
  const userProposal = {objectKey:usersKey, sourceName:'UQ_Users_Dev', destinationName:'UQ_Users_Test', newName:'UQ_Users'}
  expect(requests[0]).toEqual({path:'/api/schema-compare/rename-keys-script', body:{source:{targetId:'dev'}, destination:{targetId:'test'}, objectKeys:[ordersKey, usersKey], targetSide:'Destination', renames:[orderProposal, userProposal]}})
  await chooseSide(page, 'Source')
  await expect(page.getByRole('region', {name:'Schema adjustment script', exact:true})).toHaveCount(0)
  await page.getByLabel('Include dbo.Users in script', {exact:true}).uncheck()
  await page.getByRole('button', {name:'Rename all selected keys (1)', exact:true}).click()
  expect(requests[1].body).toEqual({source:{targetId:'dev'}, destination:{targetId:'test'}, objectKeys:[ordersKey], targetSide:'Source', renames:[orderProposal]})
  await expect(page.getByRole('heading', {name:'Key rename script — Source: Development', exact:true})).toBeVisible()
})

test('reorders one table or all eligible selected tables in either direction', async ({page}, testInfo) => {
  const requests = await setup(page)
  await openPanel(page, /Column order/)
  await expect(page.locator('.schema-column-order')).toContainText('Source: Id → Code')
  await expect(page.locator('.schema-column-order')).toContainText('Destination: Code → Id')
  await page.getByRole('button', {name:'Reorder selected tables (1)', exact:true}).click()
  expect(requests[0].body).toEqual({source:{targetId:'dev'}, destination:{targetId:'test'}, objectKeys:[ordersKey], targetSide:'Destination'})
  await expect(page.getByRole('region', {name:'Column reorder script', exact:true})).toContainText('BEGIN TRANSACTION')
  await chooseSide(page, 'Source')
  await page.getByRole('button', {name:'Reorder columns on dbo.Orders', exact:true}).click()
  expect(requests[1].body.targetSide).toBe('Source')
  await page.screenshot({path:testInfo.outputPath('schema-adjustments-desktop.png'), fullPage:true})
})

test('prevents reorder when column sets differ and prevents using stale comparisons', async ({page}) => {
  const requests = await setup(page, {mismatchedColumns:true})
  await openPanel(page, /Column order/)
  await expect(page.locator('.schema-column-order')).toContainText('Resolve missing or extra columns')
  await expect(page.getByRole('button', {name:'Reorder selected tables (0)', exact:true})).toBeDisabled()
  await expect(page.getByRole('button', {name:'Reorder columns on dbo.Orders', exact:true})).toHaveCount(0)
  await openPanel(page, /Constraint names/)
  await page.getByLabel('Source', {exact:true}).selectOption('target:qa')
  await expect(page.getByRole('button', {name:'Rename all selected keys (2)', exact:true})).toBeDisabled()
  expect(requests).toHaveLength(0)
})

test('reports errors from script generation', async ({page}) => {
  await setup(page, {error:'PK_Orders_Dev is already used by another constraint.'})
  await page.getByRole('button', {name:'Rename keys on dbo.Orders', exact:true}).click()
  await expect(page.locator('.error-message')).toContainText('already used by another constraint')
  await expect(page.getByRole('region', {name:'Schema adjustment script', exact:true})).toHaveCount(0)
})

test('the per-table action uses its editable proposal and editing clears an old script', async ({page}) => {
  const requests = await setup(page)
  await page.getByRole('button', {name:'Rename keys on dbo.Orders', exact:true}).click()
  expect(requests[0].body.renames).toEqual([{objectKey:ordersKey, sourceName:'PK_Orders_Dev', destinationName:'PK_Orders_Test', newName:'PK_Orders'}])
  await page.getByLabel('Proposed name for dbo.Orders PK_Orders_Dev', {exact:true}).fill('PK_Chosen')
  await expect(page.getByRole('region', {name:'Schema adjustment script', exact:true})).toHaveCount(0)
  await page.getByRole('button', {name:'Rename keys on dbo.Orders', exact:true}).click()
  expect(requests[1].body.renames[0].newName).toBe('PK_Chosen')
})

test('can rename unmatched keys even when compare ignores their names', async ({page}) => {
  const requests = await setup(page, {ignoredNames:true})
  await expect(page.getByText('No differences found in the supported schema objects.')).toBeVisible()
  await page.getByRole('button', {name:'Rename all selected keys (2)', exact:true}).click()
  expect(requests[0].body.objectKeys).toEqual([ordersKey, usersKey])
  await page.getByLabel('Show identical objects', {exact:true}).check()
  await expect(page.getByLabel('Include dbo.Orders in script', {exact:true})).toBeEnabled()
})

test('adjustment actions fit a phone screen', async ({page}, testInfo) => {
  await page.setViewportSize({width:390, height:844})
  await setup(page)
  await page.getByRole('button', {name:'Rename all selected keys (2)', exact:true}).click()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({path:testInfo.outputPath('schema-adjustments-mobile.png'), fullPage:true})
})
