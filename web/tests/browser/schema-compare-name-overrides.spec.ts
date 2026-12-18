import { mockWorkspaceApi } from './workspace-mocks'
import { openOptions } from './schema-compare-helpers'
import { test, expect, type Page } from '@playwright/test'

const sourcePk = 'PK__Orders__3213E83F1A2B3C4D'
const destinationPk = 'PK__Orders__3213E83F9F8E7D6C'
const sourceFk = 'FK__Orders__UserId__3B75D760'
const destinationFk = 'FK__Orders__UserId__5CD6CB2B'
const ordersKey = 'Table|dbo|Orders'

const definition = (pk:string, fk:string, extra = '') =>
  `TABLE [dbo].[Orders]\nCOLUMNS:\n  [Id] int NOT NULL${extra}\nKEYS:\n  CONSTRAINT [${pk}] PRIMARY KEY CLUSTERED ([Id] ASC)\nFOREIGN KEYS:\n  CONSTRAINT [${fk}] FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users] ([Id])`
const masked = '<ignored name>'

// A tiny stand-in for the API: the table stays "Different" until both names of
// a pair are ignored, exactly as the server decides it.
async function setup(page:Page, { extraColumn = false, renameError = '' } = {}) {
  const overrides:{ id:string, objectKey:string, schema:string, table:string, constraintName:string, createdBy:string, createdAt:string }[] = []
  const requests:{ method:string, path:string, body?:any }[] = []
  const ignored = (name:string) => overrides.some(item => item.constraintName === name)
  const view = (pk:string, fk:string, extra:string) => definition(ignored(pk) ? masked : pk, ignored(fk) ? masked : fk, extra)

  await page.route('**/api/**', async route => {
    const request = route.request(); const path = new URL(request.url()).pathname; const method = request.method()
    if (path === '/api/auth/me') return route.fulfill({ json:{ name:'Tester', canApprove:false } })
    if (path === '/api/targets') return route.fulfill({ json:[
      { id:'dev', name:'Development', tags:[], connectionStringMasked:'********' },
      { id:'test', name:'Test', tags:[], connectionStringMasked:'********' }] })
    if (path === '/api/schema-snapshots') return route.fulfill({ json:[] })
    if (path === '/api/schema-compare/name-overrides' && method === 'GET') return route.fulfill({ json:overrides })
    if (path === '/api/schema-compare/name-overrides' && method === 'POST') {
      const body = request.postDataJSON(); requests.push({ method, path, body })
      for (const name of body.constraintNames as string[]) if (!ignored(name))
        overrides.push({ id:`override-${overrides.length + 1}`, objectKey:body.objectKey, schema:'dbo', table:'Orders', constraintName:name, createdBy:'Tester', createdAt:'2026-10-06T12:00:00Z' })
      return route.fulfill({ json:overrides })
    }
    if (path.startsWith('/api/schema-compare/name-overrides/') && method === 'DELETE') {
      requests.push({ method, path })
      const index = overrides.findIndex(item => path.endsWith(`/${item.id}`)); if (index >= 0) overrides.splice(index, 1)
      return route.fulfill({ status:204 })
    }
    if (path === '/api/schema-compare/rename-script' && method === 'POST') {
      const body = request.postDataJSON(); requests.push({ method, path, body })
      if (renameError) return route.fulfill({ status:400, json:{ message:renameError } })
      const script = (side:string, pick:'sourceName'|'destinationName') => `/* ${side} */\n` + (body.renames as any[]).map(item => `EXEC sp_rename N'[dbo].[${item[pick]}]', N'${item.newName}', N'OBJECT';`).join('\nGO\n')
      return route.fulfill({ json:{ sourceLabel:'Development', destinationLabel:'Test', sourceScript:script('SOURCE', 'sourceName'), destinationScript:script('DESTINATION', 'destinationName') } })
    }
    if (path === '/api/schema-compare' && method === 'POST') {
      requests.push({ method, path })
      const mismatches = [
        ...(ignored(sourcePk) && ignored(destinationPk) ? [] : [{ kind:'PRIMARY KEY', sourceName:sourcePk, destinationName:destinationPk, suggestedName:'PK_Orders' }]),
        ...(ignored(sourceFk) && ignored(destinationFk) ? [] : [{ kind:'FOREIGN KEY', sourceName:sourceFk, destinationName:destinationFk, suggestedName:'FK_Orders_UserId' }]),
      ]
      const different = mismatches.length > 0 || extraColumn
      return route.fulfill({ json:{ sourceLabel:'Development', destinationLabel:'Test', objects:[{
        key:ordersKey, schema:'dbo', name:'Orders', type:'Table',
        sourceDefinition:view(sourcePk, sourceFk, extraColumn ? ',\n  [Note] nvarchar(50) NULL' : ''), destinationDefinition:view(destinationPk, destinationFk, ''),
        status:different ? 'Different' : 'Identical', canGenerateUpdate:different, nameMismatches:mismatches.length ? mismatches : null }] } })
    }
    return route.fulfill({ json:[] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await expect(page.getByRole('main')).toBeVisible()
  const menu = page.getByRole('button', { name: 'Open navigation' })
  if (await menu.isVisible()) await menu.click()
  await page.getByRole('button', { name:'Schema Compare', exact:true }).click()
  await page.getByRole('button', { name:'Compare schemas' }).click()
  await expect(page.locator('.schema-name-mismatch')).toBeVisible()
  return { overrides, requests }
}

test('ignores an auto-generated constraint name pair once and remembers it', async ({ page }, testInfo) => {
  const { overrides, requests } = await setup(page)
  const notice = page.locator('.schema-name-mismatch')
  await expect(notice).toContainText('2 constraints differ only by an auto-generated name')
  await expect(notice).toContainText(sourcePk)
  await expect(notice).toContainText(destinationPk)
  await expect(page.locator('.schema-code-pane.source-pane')).toContainText(sourcePk)
  await page.screenshot({ path:testInfo.outputPath('name-mismatch-desktop.png'), fullPage:true })

  await notice.getByRole('listitem').filter({ hasText:'PRIMARY KEY' }).getByRole('button', { name:'Ignore' }).click()

  await expect(notice).toContainText('1 constraint differs only by an auto-generated name')
  await expect(notice).not.toContainText(sourcePk)
  expect(requests.find(item => item.method === 'POST' && item.path.endsWith('name-overrides'))?.body)
    .toEqual({ objectKey:ordersKey, constraintNames:[sourcePk, destinationPk] })
  await expect(page.locator('.schema-code-pane.source-pane')).toContainText(masked)
  await expect(page.locator('.schema-code-pane.source-pane')).not.toContainText(sourcePk)
  // The same table stays selected while it still has a difference to review.
  await expect(page.locator('.schema-diff-heading h3')).toHaveText('dbo.Orders')

  const list = await openOptions(page, 'Ignored names')
  await expect(list.getByRole('tab', { name:'Ignored names (2)' })).toBeVisible()
  await expect(list.getByRole('listitem')).toHaveCount(2)
  await expect(list).toContainText(sourcePk)
  await expect(list).toContainText('Tester')

  // Ignoring the last pair leaves nothing to review.
  await notice.getByRole('button', { name:'Ignore' }).click()
  await expect(page.getByText('No differences found in the supported schema objects.')).toBeVisible()
  expect(overrides).toHaveLength(4)
})

test('ignore all, then removing a name brings the difference back', async ({ page }) => {
  const { overrides, requests } = await setup(page)
  await page.locator('.schema-name-mismatch').getByRole('button', { name:'Ignore all' }).click()
  await expect(page.getByText('No differences found in the supported schema objects.')).toBeVisible()
  expect(overrides.map(item => item.constraintName)).toEqual([sourcePk, destinationPk, sourceFk, destinationFk])

  const list = await openOptions(page, 'Ignored names')
  await list.getByRole('button', { name:`Stop ignoring ${sourcePk} on Orders` }).click()
  await expect(page.locator('.schema-name-mismatch')).toContainText('1 constraint differs only by an auto-generated name')
  expect(requests.filter(item => item.method === 'DELETE')).toHaveLength(1)
  await expect(list.getByRole('tab', { name:'Ignored names (3)' })).toBeVisible()
})

test('a table that still differs for another reason stays in the list after its names are ignored', async ({ page }) => {
  await setup(page, { extraColumn:true })
  await page.locator('.schema-name-mismatch').getByRole('button', { name:'Ignore all' }).click()
  await expect(page.locator('.schema-name-mismatch')).toHaveCount(0)
  await expect(page.locator('.schema-diff-heading h3')).toHaveText('dbo.Orders')
  await expect(page.locator('.schema-code-pane.source-pane')).toContainText('[Note] nvarchar(50) NULL')
  await expect(page.locator('.schema-object .schema-status.Different')).toBeVisible()
})

test('the mismatch notice fits a phone screen', async ({ page }, testInfo) => {
  await page.setViewportSize({ width:390, height:844 })
  await setup(page)
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('name-mismatch-mobile.png'), fullPage:true })
})

test('builds rename scripts for both databases with an editable, pre-filled name and runs nothing', async ({ page }, testInfo) => {
  const { overrides, requests } = await setup(page)
  // "Rename instead…" in the notice opens the Constraint names panel.
  await page.locator('.schema-name-mismatch').getByRole('button', { name:'Rename instead' }).click()
  const form = page.getByRole('region', { name:'Constraint names' })
  await expect(form.getByLabel(`Proposed name for dbo.Orders ${sourcePk}`)).toHaveValue('PK_Orders')
  await expect(form.getByLabel(`Proposed name for dbo.Orders ${sourceFk}`)).toHaveValue('FK_Orders_UserId')
  await form.getByLabel(`Proposed name for dbo.Orders ${sourceFk}`).fill('FK_Orders_Customer')
  await form.getByRole('button', { name:'Generate rename scripts for dbo.Orders' }).click()

  expect(requests.find(item => item.path.endsWith('rename-script'))?.body).toEqual({
    source:{ targetId:'dev' }, destination:{ targetId:'test' }, objectKey:ordersKey,
    renames:[{ sourceName:sourcePk, destinationName:destinationPk, newName:'PK_Orders' }, { sourceName:sourceFk, destinationName:destinationFk, newName:'FK_Orders_Customer' }] })
  const output = page.locator('.schema-rename-output')
  await expect(output.getByRole('heading', { name:'Constraint rename scripts for dbo.Orders' })).toBeVisible()
  await expect(output.getByRole('region', { name:'Source rename script' })).toContainText(`EXEC sp_rename N'[dbo].[${sourcePk}]', N'PK_Orders', N'OBJECT';`)
  await expect(output.getByRole('region', { name:'Destination rename script' })).toContainText(`EXEC sp_rename N'[dbo].[${destinationFk}]', N'FK_Orders_Customer', N'OBJECT';`)
  await expect(output.getByRole('region', { name:'Source rename script' })).not.toContainText(destinationPk)
  await page.screenshot({ path:testInfo.outputPath('rename-scripts-desktop.png'), fullPage:true })

  // Generating scripts is read-only: nothing is ignored and the difference stays.
  expect(overrides).toHaveLength(0)
  expect(requests.filter(item => item.path.endsWith('name-overrides'))).toHaveLength(0)
  await expect(page.locator('.schema-name-mismatch')).toContainText('2 constraints differ')
  await output.getByRole('button', { name:'Close' }).click()
  await expect(output).toHaveCount(0)
})

test('shows the server message when the rename scripts cannot be built', async ({ page }) => {
  await setup(page, { renameError:`Constraint [${sourcePk}] was not found on [dbo].[Orders] in Development. Compare again.` })
  await page.locator('.schema-name-mismatch').getByRole('button', { name:'Rename instead' }).click()
  await page.getByRole('button', { name:'Generate rename scripts for dbo.Orders' }).click()
  await expect(page.locator('.error-message')).toContainText('was not found on [dbo].[Orders]')
  await expect(page.locator('.schema-rename-output')).toHaveCount(0)
})
