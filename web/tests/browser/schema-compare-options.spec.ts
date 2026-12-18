import { mockWorkspaceApi } from './workspace-mocks'
import { openOptions } from './schema-compare-helpers'
import { test, expect, type Page } from '@playwright/test'

const options = {
  ignoreCase:false, ignoreWhitespace:false, ignoreComments:false, ignoreIdentifierDelimiters:true,
  defaultSchema:'dbo', ignoreDefaultSchemaQualifiers:false, ignoreColumnCollation:true,
  ignoreIdentitySeed:false, ignoreIncrement:false, ignoreWithNocheckOnCheckConstraints:true, ignoreWithNocheckOnForeignKeys:true,
  ignoreCheckConstraintValueOrder:false, matchSourceColumnOrder:false, blockOnPossibleDataLoss:false,
}
const definition = (columns:string[], untrusted:boolean, bracketed:boolean) => {
  const trust = untrusted ? ' NOT TRUSTED' : ''
  const sql = `TABLE [dbo].[Orders]\nCOLUMNS:\n  ${columns.join('\n  ')}\nKEYS:\n  CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)\nCHECKS:\n  CONSTRAINT [CK_Id] CHECK${trust} ([Id]>(0))\nFOREIGN KEYS:\n  CONSTRAINT [FK_User] FOREIGN KEY${trust} ([Id]) REFERENCES [dbo].[Users] ([Id])\nINDEXES:\n  `
  return bracketed ? sql : sql.replace(/\[([^\]]+)\]/g, '$1')
}

async function setup(page:Page, changed:boolean, scriptIssues:{severity:string, code:string, subject:string, message:string}[] = []) {
  const requests:{path:string, body:any}[] = []
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/me') return route.fulfill({json:{name:'Tester', canApprove:false}})
    if (path === '/api/targets') return route.fulfill({json:[{id:'dev', name:'Development', tags:[]}, {id:'test', name:'Test', tags:[]}]})
    if (path === '/api/schema-compare' || path === '/api/schema-compare/script' || path === '/api/schema-compare/export') {
      requests.push({path, body:route.request().postDataJSON()})
      if (path.endsWith('/export')) return route.fulfill({status:200, headers:{'Content-Type':'application/json', 'Content-Disposition':'attachment; filename="schema-compare-Development-to-Test-20261022-120000.json"'}, body:'{"format":"sql-deploy-schema-compare-export"}'})
      if (path.endsWith('/script')) return route.fulfill({json:{script:'-- Review: ALTER TABLE [dbo].[Orders] ALTER COLUMN [Name] nvarchar(40) NULL;', objectCount:1, issues:scriptIssues}})
      return route.fulfill({json:{sourceLabel:'Development', destinationLabel:'Test', objects:[{
        key:'Table|dbo|Orders', schema:'dbo', name:'Orders', type:'Table', status:changed ? 'Different' : 'Identical', canGenerateUpdate:changed,
        sourceDefinition:definition(['[Id] int NOT NULL', '[Name] nvarchar(40) COLLATE Latin1_General_CI_AS NULL'], true, true),
        destinationDefinition:definition([`[Name] nvarchar(${changed ? 60 : 40}) COLLATE SQL_Latin1_General_CP1_CI_AS NULL`, '[Id] int NOT NULL'], false, false),
        columnOrderMismatch:{sourceColumns:['Id', 'Name'], destinationColumns:['Name', 'Id'], canReorder:true},
      }]}})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page,{schemaCompare:{includedObjectTypes:['Table'],options}}); await page.goto('/')
  await page.getByRole('button', {name:'Schema Compare', exact:true}).click()
  await page.getByRole('button', {name:'Compare schemas'}).click()
  return requests
}

test('saved ignore rules reach compare and scripts and only real changes are highlighted', async ({page}) => {
  const requests = await setup(page, true)
  await expect(page.locator('.schema-status.Different')).toBeVisible()
  expect(requests[0].body).toMatchObject({objectTypes:['Table'], options})
  await openOptions(page)
  await expect(page.getByLabel('Ignore identifier delimiters ([name])')).toBeChecked()
  await expect(page.getByLabel('Ignore COLLATE clauses')).toBeChecked()
  await expect(page.getByLabel('Ignore untrusted (WITH NOCHECK) check constraints')).toBeChecked()
  await expect(page.getByLabel('Ignore untrusted (WITH NOCHECK) foreign keys')).toBeChecked()
  await expect(page.locator('.source-pane .side-line.removed')).toHaveCount(1)
  await expect(page.locator('.destination-pane .side-line.added')).toHaveCount(1)
  await expect(page.locator('.source-pane .diff-chunk')).toHaveText(['40'])
  await expect(page.locator('.destination-pane .diff-chunk')).toHaveText(['60'])
  await expect(page.locator('.source-pane')).toContainText('CHECK NOT TRUSTED')
  await expect(page.locator('.source-pane')).toContainText('COLLATE Latin1_General_CI_AS')
  await page.getByRole('button', {name:'Build update script (1)', exact:true}).click()
  await expect(page.locator('.schema-script-text')).toContainText('ALTER COLUMN [Name]')
  expect(requests[1].body.options).toEqual(options)
  await page.getByLabel('Ignore formatting whitespace', {exact:true}).check()
  await expect(page.getByRole('region', {name:'Generated schema update script', exact:true})).toHaveCount(0)
  await expect(page.getByRole('button', {name:'Build update script (1)', exact:true})).toBeDisabled()
  await page.getByLabel('Ignore formatting whitespace', {exact:true}).uncheck()
  await expect(page.getByRole('region', {name:'Generated schema update script', exact:true})).toBeVisible()
  await openOptions(page, 'Object types')
  await page.getByLabel('Include Views', {exact:true}).check()
  await expect(page.getByText('Comparison rules or object scope changed. Compare again to refresh results.', {exact:true})).toBeVisible()
  await expect(page.getByRole('region', {name:'Generated schema update script', exact:true})).toHaveCount(0)
})

test('a table with only ignored metadata and column order differences shows an unchanged diff', async ({page}) => {
  await setup(page, false)
  await expect(page.getByText('No differences found in the supported schema objects.')).toBeVisible()
  await page.getByLabel('Show identical objects', {exact:true}).check()
  await page.locator('.schema-object button').click()
  await expect(page.locator('.schema-status.Identical')).toBeVisible()
  await expect(page.locator('.schema-side-by-side .side-line.removed, .schema-side-by-side .side-line.added')).toHaveCount(0)
  await expect(page.getByText('Column order differs (ignored in comparison)', {exact:true})).toBeVisible()
})

test('every comparison flag toggles independently, refreshes results and survives a reload', async ({page}) => {
  const requests = await setup(page, true)
  await expect(page.locator('.schema-status.Different')).toBeVisible()
  await openOptions(page)
  const flags = [
    ['ignoreCase', page.getByLabel('Ignore identifier and keyword case', {exact:true})],
    ['ignoreWhitespace', page.getByLabel('Ignore formatting whitespace', {exact:true})],
    ['ignoreComments', page.getByLabel('Ignore SQL comments', {exact:true})],
    ['ignoreIdentifierDelimiters', page.getByLabel('Ignore identifier delimiters ([name])', {exact:true})],
    ['ignoreDefaultSchemaQualifiers', page.locator('.schema-default-schema input[type=checkbox]')],
    ['ignoreColumnCollation', page.getByLabel('Ignore COLLATE clauses', {exact:true})],
    ['ignoreIdentitySeed', page.getByLabel('Ignore identity seed values', {exact:true})],
    ['ignoreIncrement', page.getByLabel('Ignore identity increment values', {exact:true})],
    ['ignoreWithNocheckOnCheckConstraints', page.getByLabel('Ignore untrusted (WITH NOCHECK) check constraints', {exact:true})],
    ['ignoreWithNocheckOnForeignKeys', page.getByLabel('Ignore untrusted (WITH NOCHECK) foreign keys', {exact:true})],
    ['ignoreCheckConstraintValueOrder', page.getByLabel('Ignore order of CHECK allowed values (OR / IN)', {exact:true})],
    ['matchSourceColumnOrder', page.getByLabel('Match source column order', {exact:true})],
  ] as const
  const stale = page.getByText('Comparison rules or object scope changed. Compare again to refresh results.', {exact:true})
  for (const [flag, checkbox] of flags) for (const enabled of [!options[flag], options[flag]]) {
    await checkbox.setChecked(enabled)
    await expect(stale).toBeVisible()
    await expect(page.getByRole('button', {name:'Build update script (1)', exact:true})).toBeDisabled()
    await page.getByRole('button', {name:'Compare schemas', exact:true}).click()
    await expect(stale).toHaveCount(0)
    await expect(page.getByRole('button', {name:'Build update script (1)', exact:true})).toBeEnabled()
    expect(requests.filter(request => request.path === '/api/schema-compare').at(-1)?.body.options).toEqual({...options, [flag]:enabled})
  }
  const savedPreference=page.waitForResponse(response=>response.url().endsWith('/api/account/preferences/sql') && response.request().method()==='PUT')
  await page.getByLabel('Ignore SQL comments', {exact:true}).check()
  await savedPreference
  await page.reload()
  await page.getByRole('button', {name:'Schema Compare', exact:true}).click()
  await openOptions(page)
  await expect(page.getByLabel('Ignore SQL comments', {exact:true})).toBeChecked()
  await page.getByRole('button', {name:'Compare schemas', exact:true}).click()
  await expect(page.locator('.schema-status.Different')).toBeVisible()
  expect(requests.filter(request => request.path === '/api/schema-compare').at(-1)?.body.options).toEqual({...options, ignoreComments:true})
})

test('matching the source column order shows the order difference instead of lining the columns up', async ({page}) => {
  await setup(page, true)
  await expect(page.locator('.schema-status.Different')).toBeVisible()
  await expect(page.getByText('Column order differs (ignored in comparison)', {exact:true})).toBeVisible()
  // The destination lists Name before Id; ignoring order lines its columns up with the source, matching the order shows them as they are.
  const destinationOrder = async () => {
    const text = await page.locator('.destination-pane').innerText()
    return text.indexOf('Name nvarchar') < text.indexOf('Id int') ? 'its own order' : 'source order'
  }
  expect(await destinationOrder()).toBe('source order')
  await openOptions(page)
  await page.getByLabel('Match source column order', {exact:true}).check()
  await page.getByRole('button', {name:'Compare schemas', exact:true}).click()
  await expect(page.getByText('Column order differs (counted as a difference)', {exact:true})).toBeVisible()
  await expect.poll(destinationOrder).toBe('its own order')
})

test('drop and data-loss settings require rebuilding the script without comparing again', async ({page}) => {
  const requests = await setup(page, true)
  await expect(page.locator('.schema-status.Different')).toBeVisible()
  const build = page.getByRole('button', {name:'Build update script (1)', exact:true})
  await build.click()
  await expect(page.locator('.schema-script-text')).toBeVisible()
  expect(requests.at(-1)?.body.options.blockOnPossibleDataLoss).toBe(false)

  await openOptions(page, 'Script options')
  await page.getByLabel('Block the update if data loss might occur', {exact:true}).check()
  // Nothing about the comparison changed, so it is not asked for again; only the script built earlier is out of date.
  await expect(page.getByText('Comparison rules or object scope changed. Compare again to refresh results.', {exact:true})).toHaveCount(0)
  const outdated = page.getByText('The script options changed after this script was built. Build the update script again to apply them.', {exact:true})
  await expect(outdated).toBeVisible()
  await expect(build).toBeEnabled()
  await build.click()
  await expect.poll(() => requests.at(-1)?.body.options.blockOnPossibleDataLoss).toBe(true)
  await expect(outdated).toHaveCount(0)

  await page.getByLabel('Include destructive drops', {exact:true}).check()
  await expect(outdated).toBeVisible()
  await expect(build).toBeEnabled()
  await build.click()
  await expect.poll(() => requests.at(-1)?.body.includeDrops).toBe(true)
  await expect(outdated).toHaveCount(0)
})

test('export downloads the diagnostics file for the ticked objects', async ({page}) => {
  const requests = await setup(page, true)
  await expect(page.locator('.schema-status.Different')).toBeVisible()
  const download = page.waitForEvent('download')
  await page.getByRole('button', {name:'Export', exact:true}).click()
  expect((await download).suggestedFilename()).toBe('schema-compare-Development-to-Test-20261022-120000.json')
  const sent = requests.find(request => request.path === '/api/schema-compare/export')!.body
  expect(sent).toMatchObject({source:{targetId:'dev'}, destination:{targetId:'test'}, objectKeys:['Table|dbo|Orders'], includeDrops:false, objectTypes:['Table'], options})
})

test('the script lists what will stop it, what to check and what it already takes care of', async ({page}) => {
  await setup(page, true, [
    {severity:'Blocked', code:'default-depends', subject:'Table [dbo].[Orders]', message:'Default constraint [DF_Orders_Tax] on Table [dbo].[Orders] ([Tax]) uses Function [dbo].[fnTax], so the DROP will fail.'},
    {severity:'Warning', code:'dependent-left-behind', subject:'View [dbo].[vOrders]', message:'View [dbo].[vOrders] still refers to Table [dbo].[Orders], which this script drops.'},
    {severity:'Info', code:'foreign-key-dropped', subject:'Table [dbo].[Child]', message:'Foreign key [FK_Child_Orders] on Table [dbo].[Child] references Table [dbo].[Orders]; the script drops the key before the table.'},
  ])
  await expect(page.locator('.schema-status.Different')).toBeVisible()
  await page.getByRole('button', {name:'Build update script (1)', exact:true}).click()
  await expect(page.getByRole('alert').filter({hasText:'1 problem will stop this script when it runs.'})).toContainText('DF_Orders_Tax')
  await expect(page.getByRole('status').filter({hasText:'1 thing to check before running it.'})).toContainText('vOrders')
  await expect(page.getByText('FK_Child_Orders')).toBeHidden()
  await page.getByText('1 dependency the script already takes care of').click()
  await expect(page.getByText('FK_Child_Orders')).toBeVisible()
})
