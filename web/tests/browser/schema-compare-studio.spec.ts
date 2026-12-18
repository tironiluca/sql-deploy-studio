import { mockWorkspaceApi } from './workspace-mocks'
import { openOptions, openPanel } from './schema-compare-helpers'
import { test, expect, type Page } from '@playwright/test'

type Status = 'Different' | 'SourceOnly' | 'DestinationOnly' | 'Identical'
const object = (name: string, status: Status, extra: Record<string, unknown> = {}, type = 'Table', schema = 'dbo') => ({
  key: `${type}|${schema}|${name}`, schema, name, type, status, canGenerateUpdate: status === 'Different' || status === 'SourceOnly',
  sourceDefinition: status === 'DestinationOnly' ? undefined : `${type.toUpperCase()} [${schema}].[${name}]\nCOLUMNS:\n  [Id] int NOT NULL\n  [Total] money NOT NULL`,
  destinationDefinition: status === 'SourceOnly' ? undefined : `${type.toUpperCase()} [${schema}].[${name}]\nCOLUMNS:\n  [Id] int NOT NULL`,
  ...extra,
})
// Two separate changes (a column near the top, an index at the bottom) so the diff has two hunks to step through.
const twoHunks = {
  sourceDefinition: 'TABLE [dbo].[Orders]\nCOLUMNS:\n  [Id] int NOT NULL,\n  [Total] money NOT NULL,\n  [CreatedAt] datetime2 NOT NULL,\n  [Status] int NOT NULL,\n  [Note] nvarchar(10) NULL\nKEYS:\n  CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)\nINDEXES:\n  INDEX [IX_Orders_Status] ([Status] ASC)',
  destinationDefinition: 'TABLE [dbo].[Orders]\nCOLUMNS:\n  [Id] int NOT NULL,\n  [CreatedAt] datetime2 NOT NULL,\n  [Status] int NOT NULL,\n  [Note] nvarchar(10) NULL\nKEYS:\n  CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)\nINDEXES:',
}
const objects = [
  object('Orders', 'Different', twoHunks), object('Customers', 'Different'), object('AuditLog', 'SourceOnly'), object('LegacyImport', 'DestinationOnly'),
  object('Products', 'Identical'), object('Invoice', 'Different', {}, 'Table', 'sales'),
  object('vw_OrderTotals', 'Different', {}, 'View'), object('usp_CloseOrder', 'SourceOnly', {}, 'StoredProcedure'),
]
const pair = (kind: string, name: string, suggestedName: string) => ({ kind, sourceName: `${name}_Dev`, destinationName: `${name}_Test`, suggestedName })
const updateScript = 'BEGIN TRANSACTION;\nGO\nALTER TABLE [dbo].[Orders] ADD [Total] money NOT NULL;\nGO\nCOMMIT TRANSACTION;'

async function setup(page: Page, items: unknown[] = objects) {
  const requests: { path: string, body: any }[] = []
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: false } })
    if (path === '/api/targets') return route.fulfill({ json: [{ id: 'dev', name: 'Development', tags: [] }, { id: 'test', name: 'Test', tags: [] }] })
    if (path === '/api/schema-compare' || path === '/api/schema-compare/script') {
      requests.push({ path, body: route.request().postDataJSON() })
      if (path.endsWith('/script')) return route.fulfill({ json: { script: updateScript, objectCount: 1 } })
      return route.fulfill({ json: { sourceLabel: 'Development', destinationLabel: 'Test', objects: items } })
    }
    if (path.endsWith('/catalog')) return route.fulfill({ json: { tables: [], views: [], routines: [] } })
    if (path === '/api/queries') requests.push({ path, body: route.request().postDataJSON() })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'Schema Compare', exact: true }).click()
  await page.getByRole('button', { name: 'Compare schemas' }).click()
  await expect(page.locator('.schema-object').first()).toBeVisible()
  return requests
}
const row = (page: Page, name: string) => page.locator('.schema-object', { hasText: name })

test('the results grid groups by type, shows the action each object gets and honours drops', async ({ page }) => {
  await setup(page)
  await expect(page.locator('.schema-object-group-heading')).toHaveText([/Tables\s*\(5\)/, /Views\s*\(1\)/, /Stored procedures\s*\(1\)/])
  await expect(row(page, 'dbo.Orders').locator('.schema-action')).toHaveText('Change')
  await expect(row(page, 'dbo.AuditLog').locator('.schema-action')).toHaveText('Add')
  await expect(row(page, 'dbo.LegacyImport').locator('.schema-action')).toHaveText('Skip')
  await expect(page.getByLabel('Include dbo.LegacyImport in script')).toBeDisabled()
  await expect(row(page, 'dbo.Products')).toHaveCount(0)

  await page.getByLabel('Include destructive drops').check()
  await page.getByLabel('Include dbo.LegacyImport in script').check()
  await expect(row(page, 'dbo.LegacyImport').locator('.schema-action')).toHaveText('Delete')
  await page.getByLabel('Include dbo.Orders in script').uncheck()
  await expect(row(page, 'dbo.Orders').locator('.schema-action')).toHaveText('Skip')
  // A group with some objects ticked shows the mixed state.
  await expect(page.getByLabel('Include Tables in script')).toHaveJSProperty('indeterminate', true)
  await expect(page.getByRole('button', { name: 'Build update script (6)', exact: true })).toBeEnabled()

  await page.getByLabel('Include destructive drops').uncheck()
  await expect(row(page, 'dbo.LegacyImport').locator('.schema-action')).toHaveText('Skip')
  await expect(page.getByLabel('Include dbo.LegacyImport in script')).not.toBeChecked()
})

test('filters, search, grouping and collapsing narrow the list without touching the selection', async ({ page }) => {
  await setup(page)
  await expect(page.locator('.schema-filter-chip', { hasText: 'Different' })).toContainText('4')
  await page.getByLabel('Show identical objects', { exact: true }).check()
  await expect(row(page, 'dbo.Products')).toBeVisible()
  await page.getByLabel('Show different objects', { exact: true }).uncheck()
  await expect(row(page, 'dbo.Orders')).toHaveCount(0)
  await page.getByLabel('Show different objects', { exact: true }).check()

  await page.getByLabel('Filter objects').fill('invoice')
  await expect(page.locator('.schema-object')).toHaveCount(1)
  await page.getByLabel('Filter objects').fill('nothing matches')
  await expect(page.getByText('No objects match the current filters.')).toBeVisible()
  await page.getByLabel('Filter objects').fill('')

  await page.getByLabel('Group by').selectOption('action')
  await expect(page.locator('.schema-object-group-heading')).toHaveText([/Add\s*\(2\)/, /Change\s*\(4\)/, /Skip\s*\(1\)/, /No action\s*\(1\)/])
  await page.getByRole('button', { name: 'Collapse Add', exact: true }).click()
  await expect(row(page, 'dbo.AuditLog')).toHaveCount(0)
  await page.getByRole('button', { name: 'Expand all groups' }).click()
  await expect(row(page, 'dbo.AuditLog')).toBeVisible()
  await page.getByLabel('Group by').selectOption('schema')
  await expect(page.locator('.schema-object-group-heading')).toHaveText([/dbo\s*\(\d\)/, /sales\s*\(1\)/])
  await page.getByLabel('Group by').selectOption('none')
  await expect(page.locator('.schema-object-group-heading')).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Build update script (6)', exact: true })).toBeEnabled()
})

test('arrow keys move through the grid and the diff follows', async ({ page }) => {
  await setup(page)
  await expect(page.locator('.schema-diff-heading h3')).toHaveText('dbo.Orders')
  await row(page, 'dbo.Orders').locator('.schema-object-main').focus()
  await page.keyboard.press('ArrowDown')
  await expect(page.locator('.schema-diff-heading h3')).toHaveText('dbo.Customers')
  await expect(row(page, 'dbo.Customers').locator('.schema-object-main')).toBeFocused()
  await page.keyboard.press('ArrowUp')
  await expect(page.locator('.schema-diff-heading h3')).toHaveText('dbo.Orders')
})

test('previous and next difference step through the changed blocks', async ({ page }) => {
  await setup(page)
  const status = page.getByRole('group', { name: 'Navigate differences' })
  await expect(status).toContainText('2 differences')
  await status.getByRole('button', { name: 'Next difference' }).click()
  await expect(status).toContainText('1 of 2')
  await status.getByRole('button', { name: 'Next difference' }).click()
  await expect(status).toContainText('2 of 2')
  await status.getByRole('button', { name: 'Next difference' }).click()
  await expect(status).toContainText('1 of 2')
  await status.getByRole('button', { name: 'Previous difference' }).click()
  await expect(status).toContainText('2 of 2')
})

test('swapping the sides compares again the other way round', async ({ page }) => {
  const requests = await setup(page)
  expect(requests[0].body).toMatchObject({ source: { targetId: 'dev' }, destination: { targetId: 'test' } })
  await page.getByRole('button', { name: 'Swap source and destination' }).click()
  await expect(page.getByRole('combobox', { name: 'Source' })).toHaveValue('target:test')
  await expect(page.getByRole('combobox', { name: 'Destination' })).toHaveValue('target:dev')
  await expect.poll(() => requests.filter(item => item.path === '/api/schema-compare').length).toBe(2)
  expect(requests[1].body).toMatchObject({ source: { targetId: 'test' }, destination: { targetId: 'dev' } })
  await expect(page.getByLabel('Comparison status')).toContainText('Up to date')
})

test('the update script panel summarises what went in, warns about drops and downloads the script', async ({ page }) => {
  await setup(page)
  const panel = page.getByRole('region', { name: 'Update script', exact: true })
  await page.getByRole('tab', { name: /Update script/ }).click()
  await expect(panel).toContainText('6 objects selected')
  await page.getByLabel('Include destructive drops').check()
  await page.getByLabel('Include dbo.LegacyImport in script').check()
  await page.getByRole('button', { name: 'Build update script (7)', exact: true }).click()
  await expect(panel.getByRole('region', { name: 'Generated schema update script' })).toContainText('ALTER TABLE')
  await expect(panel).toContainText('2 Add')
  await expect(panel).toContainText('4 Change')
  await expect(panel).toContainText('1 Delete')
  await expect(panel.getByRole('note')).toContainText('drops 1 object from the destination')
  const download = page.waitForEvent('download')
  await panel.getByRole('button', { name: 'Download .sql' }).click()
  expect((await download).suggestedFilename()).toMatch(/^schema-update-Development-to-Test\.sql$/)

  // Changing the comparison marks the script as built from an earlier comparison.
  await page.getByRole('button', { name: 'Options', exact: true }).click()
  await page.getByLabel('Ignore SQL comments', { exact: true }).check()
  await expect(page.getByLabel('Comparison status')).toContainText('Out of date')
  await expect(panel).toContainText('built from an earlier comparison')
  await expect(panel.getByRole('button', { name: 'Open in Query Tab', exact: true })).toBeDisabled()
})

test('an update script opens Query lazily in a new tab on the destination without executing', async ({ page }) => {
  const requests = await setup(page)
  await expect(page.locator('.monaco-editor')).toHaveCount(0)
  await openPanel(page, /Update script/)
  const panel = page.getByRole('region', { name: 'Update script', exact: true })
  await expect(panel.getByRole('button', { name: 'Open in Query Tab', exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: 'Build update script (6)', exact: true }).click()
  await panel.getByRole('button', { name: 'Open in Query Tab', exact: true }).click()

  await expect(page.getByRole('main')).toHaveAccessibleName('Query')
  await expect(page.getByRole('tab', { name: 'Query-2.sql', exact: true })).toHaveAttribute('aria-selected', 'true')
  await expect(page.locator('.view-lines')).toContainText('ALTER TABLE [dbo].[Orders] ADD [Total] money NOT NULL;')
  await expect(page.getByRole('region', { name: 'Query execution connections' }).locator('strong')).toHaveText('Test')
  await expect(page.getByRole('region', { name: 'Query execution connections' })).toContainText('1 selected')
  await expect(page.getByLabel('Suggestions database')).toHaveValue('test')
  expect(requests.filter(item => item.path === '/api/queries')).toHaveLength(0)

  // Execution is still explicit and uses exactly the generated SQL on the destination only.
  await page.getByRole('button', { name: /Run query/ }).click()
  await expect.poll(() => requests.filter(item => item.path === '/api/queries').length).toBe(1)
  expect(requests.find(item => item.path === '/api/queries')?.body).toMatchObject({ targetIds: ['test'], sql: updateScript })
})

test('opening formatted scripts preserves existing documents and creates one tab per click', async ({ page }) => {
  const requests = await setup(page)
  await goTo(page, 'query')
  await page.getByRole('textbox', { name: 'SQL query editor' }).focus()
  await page.keyboard.press('Control+a')
  await page.keyboard.insertText('SELECT 42 AS ExistingQuery;')
  await page.getByRole('checkbox', { name: 'Test', exact: true }).check()
  await page.getByRole('button', { name: 'Compare mode', exact: true }).click()
  await goTo(page, 'schemaCompare')
  await page.getByRole('button', { name: 'Build update script (6)', exact: true }).click()
  const panel = page.getByRole('region', { name: 'Update script', exact: true })
  await panel.getByLabel('Format with my preferences').check()
  const displayedSql = (await panel.locator('.schema-script-line code').allTextContents()).join('\n')
  expect(displayedSql).not.toBe(updateScript)
  await panel.getByRole('button', { name: 'Open in Query Tab', exact: true }).click()
  await expect(page.getByRole('tablist', { name: 'SQL documents' }).getByRole('tab')).toHaveCount(2)
  await expect(page.getByRole('button', { name: 'Compare mode', exact: true })).toHaveAttribute('aria-pressed', 'false')
  await expect(page.getByRole('checkbox', { name: 'Development', exact: true })).not.toBeChecked()
  await expect(page.getByRole('checkbox', { name: 'Test', exact: true })).toBeChecked()
  await page.getByRole('button', { name: /Run query/ }).click()
  await expect.poll(() => requests.filter(item => item.path === '/api/queries').length).toBe(1)
  expect(requests.find(item => item.path === '/api/queries')?.body.sql).toBe(displayedSql)

  await page.getByRole('tab', { name: /Query-1.sql/ }).click()
  await expect(page.locator('.view-lines')).toContainText('SELECT 42 AS ExistingQuery;')
  await expect(page.getByRole('button', { name: 'Compare mode', exact: true })).toHaveAttribute('aria-pressed', 'true')
  await expect(page.getByRole('checkbox', { name: 'Development', exact: true })).toBeChecked()
  await expect(page.getByRole('checkbox', { name: 'Test', exact: true })).toBeChecked()
  await goTo(page, 'schemaCompare')
  await goTo(page, 'query')
  await expect(page.getByRole('tablist', { name: 'SQL documents' }).getByRole('tab')).toHaveCount(2)
  await goTo(page, 'schemaCompare')
  await panel.getByRole('button', { name: 'Open in Query Tab', exact: true }).click()
  await expect(page.getByRole('tablist', { name: 'SQL documents' }).getByRole('tab')).toHaveCount(3)
  await expect(page.getByRole('tab', { name: 'Query-3.sql', exact: true })).toHaveAttribute('aria-selected', 'true')
})

test('a snapshot destination leaves execution connections empty after Query connections load', async ({ page }) => {
  await setup(page)
  await page.route('**/api/schema-snapshots', route => route.fulfill({ json: [{ id: 'snap1', sourceTargetName: 'Test', environment: 'QA', objectTypes: ['Table'], objectCount: 1, createdAt: '2026-10-01T00:00:00Z' }] }))
  await goTo(page, 'targets')
  await goTo(page, 'schemaCompare')
  await page.getByLabel('Destination', { exact: true }).selectOption('snapshot:snap1')
  await page.getByRole('button', { name: 'Compare schemas' }).click()
  await page.getByRole('button', { name: 'Build update script (6)', exact: true }).click()
  let release!: () => void
  const pending = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/targets', async route => {
    await pending
    await route.fulfill({ json: [{ id: 'dev', name: 'Development', tags: [] }, { id: 'test', name: 'Test', tags: [] }] })
  })
  try {
    await page.getByRole('button', { name: 'Open in Query Tab', exact: true }).click()
    await expect(page.locator('.monaco-editor')).toBeVisible()
    release()
    await expect(page.getByRole('region', { name: 'Query execution connections' }).locator('strong')).toHaveText('Choose a connection')
    await expect(page.getByRole('region', { name: 'Query execution connections' })).toContainText('0 selected')
    await expect(page.getByRole('button', { name: /Run query/ })).toBeDisabled()
    await expect(page.getByRole('checkbox', { name: 'Development', exact: true })).not.toBeChecked()
    await expect(page.getByRole('checkbox', { name: 'Test', exact: true })).not.toBeChecked()
  } finally { release() }
})

test('constraint names are validated before a script can be built and can be reset', async ({ page }) => {
  const orders = object('Orders', 'Different', { renameMismatches: [pair('PRIMARY KEY', 'PK_Orders', 'PK_Orders'), pair('UNIQUE', 'UQ_Orders', 'UQ_Orders')] })
  await setup(page, [orders])
  await openPanel(page, /Constraint names/)
  const panel = page.getByRole('region', { name: 'Constraint names' })
  const first = panel.getByLabel('Proposed name for dbo.Orders PK_Orders_Dev', { exact: true })
  const second = panel.getByLabel('Proposed name for dbo.Orders UQ_Orders_Dev', { exact: true })
  const generate = panel.getByRole('button', { name: 'Rename all selected keys (2)', exact: true })
  await expect(first).toHaveValue('PK_Orders')
  await expect(generate).toBeEnabled()

  await first.fill('')
  await expect(panel.getByRole('alert')).toHaveText('Enter a name.')
  await expect(generate).toBeDisabled()
  await first.fill('Shared_Name'); await second.fill('shared_name')
  await expect(panel.getByRole('alert')).toHaveCount(2)
  await expect(panel.getByRole('alert').first()).toHaveText('Another constraint on this table gets the same name.')
  await expect(generate).toBeDisabled()

  await panel.getByRole('button', { name: 'Use suggested name PK_Orders', exact: true }).click()
  await expect(first).toHaveValue('PK_Orders')
  await panel.getByRole('button', { name: 'Use suggested names' }).click()
  await expect(second).toHaveValue('UQ_Orders')
  await expect(panel.getByRole('alert')).toHaveCount(0)
  await expect(generate).toBeEnabled()
})

test('the bottom panel tabs follow arrow keys and collapse', async ({ page }) => {
  const orders = object('Orders', 'Different', { renameMismatches: [pair('PRIMARY KEY', 'PK_Orders', 'PK_Orders')], columnOrderMismatch: { sourceColumns: ['Id', 'Total'], destinationColumns: ['Total', 'Id'], canReorder: true } })
  await setup(page, [orders])
  const script = page.getByRole('tab', { name: /Update script/ })
  await script.click()
  await script.press('ArrowRight')
  await expect(page.getByRole('tab', { name: /Constraint names/ })).toHaveAttribute('aria-selected', 'true')
  await page.getByRole('tab', { name: /Constraint names/ }).press('ArrowRight')
  await expect(page.getByRole('tab', { name: /Column order/ })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByRole('region', { name: 'Column order' })).toContainText('2 columns out of place')
  await page.getByRole('button', { name: 'Collapse panel' }).click()
  await expect(page.getByRole('tabpanel')).toHaveCount(0)
})

const goTo = async (page: Page, id: string) => {
  await page.evaluate(id => { window.location.hash = id }, id)
  await expect(page.locator('.app-content')).toHaveAttribute('data-page', id)
}

test('the comparison, filters and open panels survive a visit to another page', async ({ page }) => {
  const requests = await setup(page)
  await page.getByLabel('Include dbo.Orders in script').uncheck()
  await page.getByLabel('Filter objects').fill('invoice')
  await openPanel(page, /Update script/)
  await openOptions(page)

  await goTo(page, 'targets')
  await expect(page.locator('.schema-studio')).toBeHidden()
  // Escape on another page must not close the hidden Options flyout.
  await page.keyboard.press('Escape')

  await goTo(page, 'schemaCompare')
  await expect(page.locator('.schema-studio')).toBeVisible()
  await expect(page.getByRole('dialog', { name: 'Schema Compare options' })).toBeVisible()
  await expect(page.getByRole('tab', { name: /Update script/ })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByLabel('Filter objects')).toHaveValue('invoice')
  await expect(page.locator('.schema-object')).toHaveCount(1)
  await expect(page.locator('.schema-statusbar')).toContainText('Up to date')

  await page.getByLabel('Filter objects').fill('')
  await expect(page.getByLabel('Include dbo.Orders in script')).not.toBeChecked()
  await expect(page.getByLabel('Include dbo.Customers in script')).toBeChecked()
  expect(requests.filter(item => item.path === '/api/schema-compare')).toHaveLength(1)
})

test('Compare… on a snapshot picks it as the source even when Schema Compare is already open', async ({ page }) => {
  await setup(page)
  await page.route('**/api/schema-snapshots', route => route.fulfill({ json: [{ id: 'snap1', sourceTargetName: 'Development', environment: 'Prod', description: 'baseline', objectTypes: ['Table'], objectCount: 3, capturedBy: 'Tester', createdAt: '2026-10-01T00:00:00Z' }] }))
  const source = page.getByLabel('Source', { exact: true })

  await goTo(page, 'schemaSnapshots')
  await page.getByRole('button', { name: 'Compare…' }).click()
  await expect(page.locator('.app-content')).toHaveAttribute('data-page', 'schemaCompare')
  await expect(source).toHaveValue('snapshot:snap1')

  await source.selectOption('target:dev')
  await goTo(page, 'schemaSnapshots')
  await page.getByRole('button', { name: 'Compare…' }).click()
  await expect(source).toHaveValue('snapshot:snap1')
})
