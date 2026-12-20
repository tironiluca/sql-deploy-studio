import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

const draft = {
  fileName: '20261015093000_schema_sync.sql', version: '20261015093000', objectCount: 1,
  warnings: ['1 change(s) in the Up script are only comments for you to review (data-bearing or destructive changes); they will not run until you turn them into real statements.'],
  content: '-- +migrate Up\nCREATE TABLE [dbo].[Orders] ([Id] int NOT NULL);\nGO\n\n-- +migrate Down\nDROP TABLE [dbo].[Orders];\nGO\n',
}

async function setup(page: Page, save: (body: any) => { status: number, json: any } = () => ({ status: 200, json: { file: draft.fileName, version: draft.version } })) {
  const calls: { path: string, body: any }[] = []
  await page.route('**/api/**', async route => {
    const request = route.request(); const path = new URL(request.url()).pathname; const method = request.method()
    const body = method === 'POST' ? request.postDataJSON() : undefined
    if (method === 'POST') calls.push({ path, body })
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: false } })
    if (path === '/api/targets') return route.fulfill({ json: [{ id: 'dev', name: 'Development', tags: [] }, { id: 'test', name: 'Test', tags: [] }] })
    if (path === '/api/schema-snapshots') return route.fulfill({ json: [] })
    if (path === '/api/schema-compare/name-overrides') return route.fulfill({ json: [] })
    if (path === '/api/schema-compare' && method === 'POST') return route.fulfill({ json: { sourceLabel: 'Development', destinationLabel: 'Test', objects: [
      { key: 'Table|dbo|Orders', schema: 'dbo', name: 'Orders', type: 'Table', sourceDefinition: 'TABLE [dbo].[Orders]', destinationDefinition: null, status: 'SourceOnly', canGenerateUpdate: true }] } })
    if (path === '/api/schema-compare/migration') return route.fulfill({ json: draft })
    if (path === '/api/migrations' && method === 'POST') { const result = save(body); return route.fulfill(result) }
    if (path === '/api/migrations') return route.fulfill({ json: [{ file: draft.fileName, version: draft.version, hasDown: true, modifiedAt: '2026-10-15T09:30:00Z' }] })
    if (path === '/api/migrations/lint') return route.fulfill({ json: [] })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name: 'Schema Compare', exact: true }).click()
  await page.getByRole('combobox', { name: 'Source' }).selectOption('target:dev')
  await page.getByRole('combobox', { name: 'Destination' }).selectOption('target:test')
  await page.getByRole('button', { name: 'Compare schemas' }).click()
  await page.getByRole('checkbox', { name: 'Include dbo.Orders in script' }).check()
  return calls
}

test('drafts an Up/Down migration from the selected changes, saves it and opens Deploy with it ticked', async ({ page }, testInfo) => {
  const calls = await setup(page)
  await page.getByRole('button', { name: 'Save as migration… (1)' }).click()
  const editor = page.getByRole('region', { name: 'Migration draft' })
  await expect(editor.getByRole('textbox', { name: 'Migration SQL' })).toHaveValue(draft.content)
  await expect(editor.getByRole('list', { name: 'Draft warnings' })).toContainText('only comments for you to review')
  await expect(editor.getByLabel('File name')).toHaveValue(draft.fileName)
  await page.screenshot({ path: testInfo.outputPath('migration-draft.png'), fullPage: true })

  const draftRequest = calls.find(c => c.path === '/api/schema-compare/migration')!.body
  expect(draftRequest).toMatchObject({ source: { targetId: 'dev' }, destination: { targetId: 'test' }, objectKeys: ['Table|dbo|Orders'], includeDrops: false })

  await editor.getByLabel('File name').fill('0100_orders.sql')
  await editor.getByRole('textbox', { name: 'Migration SQL' }).fill(draft.content + '-- reviewed\n')
  await editor.getByRole('button', { name: 'Save as migration' }).click()
  await expect(editor.getByRole('status')).toContainText('Saved ' + draft.fileName)
  expect(calls.find(c => c.path === '/api/migrations')!.body).toEqual({ fileName: '0100_orders.sql', content: draft.content + '-- reviewed\n', overwrite: false })

  await editor.getByRole('button', { name: 'Open in Deploy' }).click()
  await expect(page.getByRole('heading', { name: 'Choose migrations' })).toBeVisible()
  await expect(page.getByRole('checkbox', { name: new RegExp(draft.fileName) })).toBeChecked()
  await expect(page.getByText(/Consider a compile check or transaction simulation \(where supported\)/)).toBeVisible()
})

test('a name collision is reported and the draft stays editable', async ({ page }) => {
  await setup(page, () => ({ status: 409, json: { message: 'A migration named 0100_orders.sql already exists.' } }))
  await page.getByRole('button', { name: 'Save as migration… (1)' }).click()
  const editor = page.getByRole('region', { name: 'Migration draft' })
  await editor.getByRole('button', { name: 'Save as migration' }).click()
  await expect(editor.getByRole('alert')).toContainText('already exists')
  await expect(editor.getByLabel('File name')).toBeEnabled()
  await expect(editor.getByRole('button', { name: 'Save as migration' })).toBeEnabled()
})

test('the draft button needs at least one selected change', async ({ page }) => {
  await setup(page)
  await page.getByRole('checkbox', { name: 'Include dbo.Orders in script' }).uncheck()
  await expect(page.getByRole('button', { name: /Save as migration…/ })).toBeDisabled()
})
