import { test, expect, type Page } from '@playwright/test'
import { readFile } from 'node:fs/promises'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = [
  { id:'dev', name:'Development', tags:['DEV'], connectionStringMasked:'********' },
  { id:'qa', name:'Testing', tags:['QA'], connectionStringMasked:'********' },
  { id:'prod', name:'Production', tags:['PROD'], connectionStringMasked:'********' },
]
const result = (rows:unknown[][], columns = ['Id', 'Name'], truncated = false) => ({ columns, rows, rowCount:rows.length, truncated })
const data = {
  dev:result([[1, 'Alice'], [2, 'Old name'], [3, 'Deleted'], [4, null]]),
  qa:result([[4, null], [1, 'Alice'], [2, 'New name'], [5, 'Added']]),
  prod:result([[1, 'Alice'], [2, 'Old name'], [3, 'Deleted'], [4, null]]),
}
async function setup(page:Page, response:Record<string, { result?:ReturnType<typeof result>, error?:string }> = Object.fromEntries(Object.entries(data).map(([id, result]) => [id, { result }]))) {
  const requests:any[] = []
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json:targets })
    if (path.endsWith('/catalog')) return route.fulfill({ json:{ tables:[], views:[], routines:[] } })
    if (path === '/api/queries') {
      const payload = route.request().postDataJSON(); requests.push(payload)
      return route.fulfill({ json:payload.targetIds.map((id:string) => ({ targetId:id, targetName:targets.find(target => target.id === id)!.name, ...response[id] })) })
    }
    return route.fulfill({ json:[] })
  })
  await mockWorkspaceApi(page)
  await page.goto('/#query')
  await expect(page.locator('.monaco-editor')).toBeVisible()
  await expect(page.getByRole('checkbox', { name:'Development DEV', exact:true })).toBeChecked()
  await writeSql(page, 'SELECT Id, Name FROM dbo.Users;')
  return requests
}
async function writeSql(page:Page, sql:string) {
  await page.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+a'); await page.keyboard.insertText(sql); await page.keyboard.press('Escape')
}
async function runComparison(page:Page) {
  await page.getByRole('button', { name:'Compare mode', exact:true }).click()
  await page.getByRole('checkbox', { name:'Testing QA', exact:true }).check()
  await page.getByRole('button', { name:/Run comparison/ }).click()
  await expect(page.getByRole('status', { name:'Difference summary' })).toBeVisible()
}
async function selectIdKey(page:Page) {
  await page.getByText(/^Key columns \(/).click()
  await page.getByRole('group', { name:'Comparison key columns' }).getByRole('checkbox', { name:'Id', exact:true }).check()
  await page.getByText(/^Key columns \(/).click()
}

test('runs one SELECT across connections and renders keyed changes, direction, and raw results', async ({ page }) => {
  const requests = await setup(page)
  await page.getByRole('button', { name:'Compare mode', exact:true }).click()
  await expect(page.getByRole('button', { name:/Run comparison/ })).toBeDisabled()
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('Choose at least 2')
  await page.getByRole('checkbox', { name:'Testing QA', exact:true }).check()
  await page.getByRole('checkbox', { name:'Production PROD', exact:true }).check()
  await page.getByRole('button', { name:/Run comparison/ }).click()
  const summary = page.getByRole('status', { name:'Difference summary' })
  await expect(summary).toContainText('+ 2 added')
  expect(requests).toEqual([{ targetIds:['dev', 'qa', 'prod'], sql:'SELECT Id, Name FROM dbo.Users;', compare:true }])
  await selectIdKey(page)
  await expect(summary).toContainText('+ 1 added')
  await expect(summary).toContainText('− 1 removed')
  await expect(summary).toContainText('1 changed')
  await expect(summary).toContainText('2 unchanged')
  await expect(page.locator('.query-diff-removed .query-diff-changed-cell')).toHaveText('Old name')
  await expect(page.locator('.query-diff-added .query-diff-changed-cell')).toHaveText('New name')
  await expect(page.getByRole('cell', { name:'Alice', exact:true })).toHaveCount(0)
  await page.getByRole('checkbox', { name:'Show unchanged', exact:true }).check()
  await expect(page.getByRole('cell', { name:'Alice', exact:true })).toBeVisible()
  await page.getByRole('combobox', { name:'Compared connection (+)', exact:true }).selectOption('prod')
  await expect(summary).toContainText('0 changed')
  await page.getByRole('checkbox', { name:'Show unchanged', exact:true }).uncheck()
  await expect(page.getByText('Captured results are identical.', { exact:true })).toBeVisible()
  await page.getByRole('combobox', { name:'Compared connection (+)', exact:true }).selectOption('qa')
  await page.getByRole('button', { name:'Swap comparison connections', exact:true }).click()
  await expect(page.getByRole('combobox', { name:'Baseline (−)', exact:true })).toHaveValue('qa')
  await expect(page.locator('.query-diff-removed .query-diff-changed-cell')).toHaveText('New name')
  await page.getByRole('button', { name:'Results (3)', exact:true }).click()
  await expect(page.getByRole('grid')).toBeVisible()
  await page.getByRole('button', { name:'Compare', exact:true }).click()
  await expect(page.getByRole('combobox', { name:'Baseline (−)', exact:true })).toHaveValue('qa')
  expect(requests).toHaveLength(1)
  await page.screenshot({ path:'test-results/query-comparison.png' })
})

test('the keyboard shortcut compares only the selected SELECT with identical parameter inputs', async ({ page }) => {
  const requests = await setup(page)
  await writeSql(page, "SELECT 'ignored';\nSELECT @id AS Id;")
  await page.getByText('Query parameters (0)', { exact:true }).click()
  await page.getByRole('button', { name:'Add query parameter', exact:true }).click()
  await page.getByLabel('Parameter 1 name', { exact:true }).fill('id')
  await page.getByLabel('Parameter 1 type', { exact:true }).selectOption('Int')
  await page.getByLabel('Value for id', { exact:true }).fill('42')
  await page.getByText('Query parameters (1)', { exact:true }).click()
  await page.getByRole('button', { name:'Compare mode', exact:true }).click()
  await page.getByRole('checkbox', { name:'Testing QA', exact:true }).check()
  await page.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+End'); await page.keyboard.press('Home'); await page.keyboard.press('Shift+End')
  await expect(page.getByRole('button', { name:/Compare selection/ })).toBeEnabled()
  await page.keyboard.press('Control+Enter')
  await expect(page.getByRole('status', { name:'Difference summary' })).toBeVisible()
  expect(requests).toEqual([{
    targetIds:['dev', 'qa'], sql:'SELECT @id AS Id;', compare:true,
    parameterDefinitions:[{ name:'id', type:'Int', required:true, identifier:false }], parameters:{ id:'42' },
  }])
})

test('duplicate keys, different columns, partial results, and connection errors stay explicit', async ({ page }) => {
  await setup(page, {
    dev:{ result:result([[1, 'first'], [1, 'duplicate']], ['Id', 'Name'], true) },
    qa:{ result:result([[1, 'first', null]], ['Id', 'Name', 'Extra']) },
    prod:{ error:'Permission denied for this query.' },
  })
  await page.getByRole('checkbox', { name:'Production PROD', exact:true }).check()
  await runComparison(page)
  await expect(page.getByText(/Partial comparison: Development \(2 rows\)/)).toBeVisible()
  await expect(page.getByText(/Columns differ: \+ Extra/)).toBeVisible()
  await expect(page.getByText('Production: Permission denied for this query.', { exact:true })).toBeVisible()
  await selectIdKey(page)
  await expect(page.getByRole('alert').filter({ hasText:'Baseline contains duplicate' })).toBeVisible()
  await expect(page.getByRole('status', { name:'Difference summary' })).toHaveCount(0)
  await page.getByText(/^Key columns \(/).click()
  await page.getByRole('button', { name:'Compare entire rows', exact:true }).click()
  await page.getByText(/^Key columns \(/).click()
  await page.getByRole('combobox', { name:'Compared connection (+)', exact:true }).selectOption('prod')
  await expect(page.getByText(/Both connections must return successful results/)).toBeVisible()
  await expect(page.getByRole('table', { name:/Result differences:/ })).toHaveCount(0)
})

test('matching partial rows never claim full equality and compare mode rejects server validation failures', async ({ page }) => {
  await setup(page, { dev:{ result:result([[1, 'same']], ['Id', 'Name'], true) }, qa:{ result:result([[1, 'same']]) } })
  await runComparison(page)
  await expect(page.getByText('Captured rows match. Full results may differ because the result limit was reached.', { exact:true })).toBeVisible()
  await page.route('**/api/queries', route => route.fulfill({ status:400, json:{ message:'Compare mode requires a single read-only SELECT statement (a WITH CTE is supported).' } }))
  await writeSql(page, 'DELETE FROM dbo.Users;')
  await page.getByRole('button', { name:/Run comparison/ }).click()
  await expect(page.getByRole('alert').filter({ hasText:'Compare mode requires a single read-only SELECT' })).toBeVisible()
  await expect(page.getByRole('table', { name:/Result differences:/ })).toHaveCount(0)
})

test('comparison settings and a background run stay with their SQL document', async ({ page }) => {
  await setup(page)
  await runComparison(page)
  await selectIdKey(page)
  await page.getByRole('checkbox', { name:'Show unchanged', exact:true }).check()
  await page.getByRole('button', { name:'Swap comparison connections', exact:true }).click()
  let release!:() => void
  const pending = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/queries', async route => { await pending; await route.fulfill({ json:targets.slice(0, 2).map(target => ({ targetId:target.id, targetName:target.name, result:data[target.id as 'dev'|'qa'] })) }) })
  const request = page.waitForRequest('**/api/queries')
  await page.getByRole('button', { name:/Run comparison/ }).click(); await request
  await page.getByRole('button', { name:'New SQL query', exact:true }).click()
  await expect(page.getByRole('button', { name:'Compare mode', exact:true })).toHaveAttribute('aria-pressed', 'false')
  release()
  await expect(page.getByRole('button', { name:'Close Query-1.sql', exact:true })).toBeEnabled()
  await expect(page.getByRole('table', { name:/Result differences:/ })).toHaveCount(0)
  await page.getByRole('tab', { name:/Query-1.sql/ }).click()
  await expect(page.getByRole('button', { name:'Compare mode', exact:true })).toHaveAttribute('aria-pressed', 'true')
  await expect(page.getByRole('combobox', { name:'Baseline (−)', exact:true })).toHaveValue('qa')
  await expect(page.getByRole('checkbox', { name:'Show unchanged', exact:true })).toBeChecked()
  await expect(page.getByRole('status', { name:'Difference summary' })).toContainText('1 changed')
})

test('pagination, filtering, and CSV export work for a large comparison', async ({ page }) => {
  await setup(page, {
    dev:{ result:result(Array.from({ length:205 }, (_, index) => [index, `old ${index}`])) },
    qa:{ result:result(Array.from({ length:205 }, (_, index) => [index, `new ${index}`])) },
  })
  await runComparison(page); await selectIdKey(page)
  await expect(page.getByText('Page 1 of 3', { exact:true })).toBeVisible()
  await page.getByRole('button', { name:'Next', exact:true }).click()
  await expect(page.getByText('Page 2 of 3', { exact:true })).toBeVisible()
  const download = page.waitForEvent('download')
  await page.getByRole('button', { name:'Export diff CSV', exact:true }).click()
  const file = await download
  expect(file.suggestedFilename()).toBe('Development-vs-Testing-diff.csv')
  const csv = await readFile((await file.path())!, 'utf8')
  expect(csv).toContain('old 204'); expect(csv).toContain('new 204')
  expect(csv.split('\r\n')).toHaveLength(411)
  await page.getByRole('searchbox', { name:'Filter differences', exact:true }).fill('new 204')
  await expect(page.getByText('1 / 205 records shown', { exact:true })).toBeVisible()
  await expect(page.getByRole('cell', { name:'old 204', exact:true })).toBeVisible()
  await expect(page.getByRole('cell', { name:'new 204', exact:true })).toBeVisible()
})

test('filtered comparison rows remain visible when resizing and expanding the results', async ({ page }) => {
  await setup(page, {
    dev:{ result:result(Array.from({ length:205 }, (_, index) => [index, `old ${index}`])) },
    qa:{ result:result(Array.from({ length:205 }, (_, index) => [index, `new ${index}`])) },
  })
  await runComparison(page); await selectIdKey(page)
  await page.getByRole('button', { name:'Next', exact:true }).click()
  await page.getByRole('searchbox', { name:'Filter differences', exact:true }).fill('new 204')
  await expect(page.getByText('1 / 205 records shown', { exact:true })).toBeVisible()
  for (const viewport of [{ width:1366, height:768 }, { width:390, height:844 }]) {
    await page.setViewportSize(viewport)
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
    await page.getByRole('region', { name:'Result differences', exact:true }).scrollIntoViewIfNeeded()
    await expect(page.getByRole('button', { name:'Export diff CSV', exact:true })).toBeVisible()
    await expect(page.getByRole('table', { name:/Result differences:/ })).toBeVisible()
    await expect(page.getByRole('cell', { name:'old 204', exact:true })).toBeInViewport()
    await page.getByRole('button', { name:'Expand comparison', exact:true }).click()
    await expect(page.getByRole('textbox', { name:'SQL query editor', exact:true })).toBeHidden()
    await expect(page.getByRole('cell', { name:'new 204', exact:true })).toBeInViewport()
    await page.screenshot({ path:`test-results/query-comparison-${viewport.width}.png`, fullPage:true })
    await page.getByRole('button', { name:'Show SQL editor', exact:true }).click()
    await expect(page.locator('.query-editor-resize')).toBeVisible()
    await page.getByRole('textbox', { name:'SQL query editor', exact:true }).focus()
    await page.keyboard.press('Control+End'); await page.keyboard.insertText(' -- restored editor')
    await expect(page.locator('.view-lines')).toContainText('restored editor')
    await page.keyboard.press('Control+z')
  }
})

async function mockUsersTable(page:Page) {
  const tableRequests:string[] = []
  await page.route('**/api/explorer/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith('/catalog')) return route.fulfill({ json:{ tables:[{ schema:'dbo', name:'Users', columnCount:2 }], views:[], routines:[] } })
    if (path.includes('/objects/')) {
      tableRequests.push(path)
      return route.fulfill({ json:{ columns:[{ ordinal:1, name:'Id', type:'int', isNullable:false, isIdentity:true }, { ordinal:2, name:'Name', type:'nvarchar(100)', isNullable:true }] } })
    }
    return route.fallback()
  })
  return tableRequests
}

test('Export update script brings the baseline in line with the compared connection', async ({ page, context }) => {
  await context.grantPermissions(['clipboard-read', 'clipboard-write'])
  await setup(page)
  const tableRequests = await mockUsersTable(page)
  await runComparison(page)
  const exportButton = page.getByRole('button', { name:'Export update script', exact:true })
  await expect(exportButton).toBeDisabled()
  await expect(exportButton).toHaveAttribute('title', 'Choose key columns to script updates')
  await selectIdKey(page)
  await expect(exportButton).toBeEnabled()
  await exportButton.click()
  const dialog = page.getByRole('dialog', { name:'Export update script — Development' })
  await expect(dialog.getByLabel('Table')).toHaveValue(/Users/)
  const script = dialog.getByRole('textbox', { name:'Update script' })
  await expect(script).toHaveValue(/-- Update script for \[dbo\]\.\[Users\] on Development \(baseline\): makes it match Testing \(compared\)\./)
  await expect(script).toHaveValue(/SET XACT_ABORT ON;\nBEGIN TRANSACTION;/)
  await expect(script).toHaveValue(/DELETE FROM \[dbo\]\.\[Users\] WHERE \[Id\] = 3;/)
  await expect(script).toHaveValue(/UPDATE \[dbo\]\.\[Users\] SET \[Name\] = N'New name' WHERE \[Id\] = 2;/)
  await expect(script).toHaveValue(/SET IDENTITY_INSERT \[dbo\]\.\[Users\] ON;\nINSERT INTO \[dbo\]\.\[Users\] \(\[Id\], \[Name\]\) VALUES \(5, N'Added'\);\nSET IDENTITY_INSERT \[dbo\]\.\[Users\] OFF;/)
  await expect(script).toHaveValue(/COMMIT TRANSACTION;\n$/)
  expect(tableRequests).toEqual(['/api/explorer/targets/dev/objects/dbo/Users'])
  await page.screenshot({ path:'test-results/query-update-script.png' })

  await dialog.getByRole('checkbox', { name:'DELETE removed (1)', exact:true }).uncheck()
  await expect(script).not.toHaveValue(/DELETE FROM/)
  await expect(script).toHaveValue(/UPDATE \[dbo\]\.\[Users\]/)
  await dialog.getByRole('button', { name:'Copy', exact:true }).click()
  await expect(dialog.getByText('Copied to clipboard.')).toBeVisible()
  expect(await page.evaluate(() => navigator.clipboard.readText())).toContain("SET [Name] = N'New name' WHERE [Id] = 2;")
  const download = page.waitForEvent('download')
  await dialog.getByRole('button', { name:'Download .sql', exact:true }).click()
  const file = await download
  expect(file.suggestedFilename()).toBe('Development-Users-update.sql')
  expect(await readFile((await file.path())!, 'utf8')).toContain("INSERT INTO [dbo].[Users] ([Id], [Name]) VALUES (5, N'Added');")
  await dialog.getByRole('button', { name:'Close update script export' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(exportButton).toBeFocused()

  await page.getByRole('button', { name:'Swap comparison connections', exact:true }).click()
  await exportButton.click()
  const swapped = page.getByRole('dialog', { name:'Export update script — Testing' })
  await expect(swapped.getByRole('textbox', { name:'Update script' })).toHaveValue(/DELETE FROM \[dbo\]\.\[Users\] WHERE \[Id\] = 5;[\s\S]*SET \[Name\] = N'Old name' WHERE \[Id\] = 2;[\s\S]*VALUES \(3, N'Deleted'\);/)
  expect(tableRequests.at(-1)).toBe('/api/explorer/targets/qa/objects/dbo/Users')
})

test('Export update script follows the filter and asks for the table when the query has none', async ({ page }) => {
  await setup(page)
  await mockUsersTable(page)
  await writeSql(page, 'SELECT Id, Name FROM (SELECT 1 AS Id, 2 AS Name) d')
  await runComparison(page); await selectIdKey(page)
  await page.getByRole('searchbox', { name:'Filter differences', exact:true }).fill('Added')
  await page.getByRole('button', { name:'Export update script', exact:true }).click()
  const dialog = page.getByRole('dialog')
  const script = dialog.getByRole('textbox', { name:'Update script' })
  await expect(dialog.getByText('Choose the table these rows were selected from.', { exact:false })).toBeVisible()
  await expect(script).toHaveValue('')
  await dialog.getByLabel('Table').selectOption({ label:'dbo.Users' })
  await expect(script).toHaveValue(/VALUES \(5, N'Added'\);/)
  await expect(script).not.toHaveValue(/DELETE FROM|UPDATE \[/)
  await expect(dialog.getByRole('checkbox', { name:'DELETE removed (0)', exact:true })).toBeDisabled()
  await expect(dialog.getByRole('checkbox', { name:'INSERT added (1)', exact:true })).toBeChecked()
})

test('Export update script is blocked when the result limit was reached', async ({ page }) => {
  await setup(page, { dev:{ result:result([[1, 'same'], [2, 'old']], ['Id', 'Name'], true) }, qa:{ result:result([[1, 'same'], [2, 'new']]) } })
  await runComparison(page); await selectIdKey(page)
  const exportButton = page.getByRole('button', { name:'Export update script', exact:true })
  await expect(exportButton).toBeDisabled()
  await expect(exportButton).toHaveAttribute('title', /partial results/)
})

test('an update script opens in a new Query tab on the baseline without running, and the comparison stays', async ({ page }) => {
  const requests = await setup(page)
  await mockUsersTable(page)
  await runComparison(page); await selectIdKey(page)
  await page.getByRole('button', { name:'Export update script', exact:true }).click()
  const dialog = page.getByRole('dialog', { name:'Export update script — Development' })
  await expect(dialog.getByRole('button', { name:'Open in Query Tab', exact:true })).toBeEnabled()
  await dialog.getByRole('checkbox', { name:'DELETE removed (1)', exact:true }).uncheck()
  await dialog.getByRole('button', { name:'Open in Query Tab', exact:true }).click()

  await expect(dialog).toHaveCount(0)
  await expect(page.getByRole('tab', { name:'Query-2.sql', exact:true })).toHaveAttribute('aria-selected', 'true')
  await expect(page.locator('.view-lines')).toContainText("UPDATE [dbo].[Users] SET [Name] = N'New name' WHERE [Id] = 2;")
  await expect(page.locator('.view-lines')).not.toContainText('DELETE FROM')
  await expect(page.getByRole('button', { name:'Compare mode', exact:true })).toHaveAttribute('aria-pressed', 'false')
  await expect(page.getByRole('checkbox', { name:'Development DEV', exact:true })).toBeChecked()
  await expect(page.getByRole('checkbox', { name:'Testing QA', exact:true })).not.toBeChecked()
  await expect(page.getByRole('tab', { name:/Query-2.sql/ })).not.toContainText('●')
  expect(requests).toHaveLength(1)

  await page.getByRole('tab', { name:/Query-1.sql/ }).click()
  await expect(page.getByRole('status', { name:'Difference summary' })).toContainText('1 changed')
  await page.getByRole('button', { name:'Swap comparison connections', exact:true }).click()
  await page.getByRole('button', { name:'Export update script', exact:true }).click()
  await page.getByRole('dialog', { name:'Export update script — Testing' }).getByRole('button', { name:'Open in Query Tab', exact:true }).click()
  await expect(page.getByRole('tab', { name:'Query-3.sql', exact:true })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByRole('checkbox', { name:'Testing QA', exact:true })).toBeChecked()
  await expect(page.getByRole('checkbox', { name:'Development DEV', exact:true })).not.toBeChecked()
  expect(requests).toHaveLength(1)
})
