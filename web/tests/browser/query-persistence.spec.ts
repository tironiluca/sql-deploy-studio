import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = [
  { id:'dev', name:'Development', tags:['DEV'], connectionStringMasked:'Server=dev' },
  { id:'test', name:'Testing', tags:['QA'], connectionStringMasked:'Server=test' },
]

async function setup(page:Page, hash = 'query') {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json:targets })
    if (path.endsWith('/catalog')) return route.fulfill({ json:{ tables:[], views:[], routines:[] } })
    if (path === '/api/queries') return route.fulfill({ json:[{
      targetId:'dev', targetName:'Development', result:{ columns:['Value'], rows:[[42]], rowCount:1 },
    }] })
    return route.fulfill({ json:[] })
  })
  await mockWorkspaceApi(page)
  await page.route('**/api/workspace/session', route => route.fulfill({ json:{
    userId:'test-user', name:'Tester', workspaceId:route.request().headers()['x-sqldeploy-workspace'] ?? 'project:test-project', isAdministrator:false,
    workspaces:[{ id:'project:test-project', name:'Test project', permissions:'All' }, { id:'project:other', name:'Other project', permissions:'All' }],
  } }))
  await page.goto(`/#${hash}`)
}

async function writeSql(page:Page, sql:string) {
  await page.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+a')
  await page.keyboard.insertText(sql)
  await page.keyboard.press('Escape')
}

test('query documents, results, editor history and layout survive navigation and browser history', async ({ page }) => {
  const errors:string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await setup(page)
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
  await writeSql(page, 'SELECT 1;')
  await page.keyboard.press('Control+End')
  await page.keyboard.insertText('\nSELECT 2;')
  await page.keyboard.press('Escape')
  await page.getByRole('button', { name:/Run query/ }).click()
  await expect(page.getByRole('gridcell', { name:'42', exact:true })).toBeVisible()
  const splitter = page.getByRole('separator', { name:'Resize results panel', exact:true })
  await splitter.focus()
  await page.keyboard.press('ArrowUp')
  await page.getByRole('button', { name:'New SQL query', exact:true }).click()
  await writeSql(page, 'SELECT 3;')
  await page.getByRole('checkbox', { name:'Testing QA' }).check()
  await page.getByRole('tab', { name:'Objects', exact:true }).click()
  await page.getByLabel('Suggestions database').selectOption('test')
  await page.getByRole('button', { name:'Import JSON', exact:true }).click()
  await expect(page.getByRole('main')).toHaveAccessibleName('Import JSON')
  await expect(page.locator('.query-studio')).toBeHidden()
  await page.keyboard.press('Control+Alt+n')
  await page.keyboard.press('Control+j')
  await page.goBack()
  await expect(page.getByRole('tab', { name:/Query-2.sql/ })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByRole('tab', { name:/Query-3.sql/ })).toHaveCount(0)
  await expect(page.locator('.view-lines')).toContainText('SELECT 3;')
  await expect(page.getByLabel('Suggestions database')).toHaveValue('test')
  await expect(splitter).toHaveAttribute('aria-valuenow', '43')
  await page.getByRole('tab', { name:/^Connections/ }).click()
  await expect(page.getByRole('checkbox', { name:'Testing QA' })).toBeChecked()
  await page.getByRole('tab', { name:/Query-1.sql/ }).click()
  await expect(page.locator('.query-editor-status')).toContainText('Ln 2, Col 10')
  await expect(page.getByRole('checkbox', { name:'Testing QA' })).not.toBeChecked()
  await expect(page.getByRole('gridcell', { name:'42', exact:true })).toBeVisible()
  await page.getByRole('searchbox', { name:'Filter Value' }).fill('42')
  await page.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+z')
  await expect(page.locator('.view-lines')).not.toContainText('SELECT 2;')
  await page.goForward()
  await expect(page.getByRole('main')).toHaveAccessibleName('Import JSON')
  await page.getByRole('button', { name:'Query', exact:true }).click()
  await expect(page.getByRole('tab', { name:/Query-1.sql/ })).toHaveAttribute('aria-selected', 'true')
  await expect(page.getByRole('searchbox', { name:'Filter Value' })).toHaveValue('42')
  expect(errors).toEqual([])
})

test('queries finish while away and closed documents stay discarded after returning', async ({ page }) => {
  await setup(page)
  let release!:() => void
  const pending = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/queries', async route => {
    await pending
    await route.fulfill({ json:[{ targetId:'dev', targetName:'Development', result:{ columns:['Value'], rows:[[42]], rowCount:1 } }] })
  })
  try {
    await writeSql(page, 'SELECT 42;')
    const request = page.waitForRequest(request => request.url().endsWith('/api/queries'))
    await page.getByRole('button', { name:/Run query/ }).click()
    await request
    await page.getByRole('button', { name:'New SQL query', exact:true }).click()
    await writeSql(page, 'SELECT 7;')
    await page.getByRole('button', { name:'Import JSON', exact:true }).click()
    release()
    const closeFirst = page.getByRole('button', { name:'Close Query-1.sql', exact:true, includeHidden:true })
    await expect(closeFirst).toBeEnabled()
    await page.getByRole('button', { name:'Query', exact:true }).click()
    await expect(page.getByRole('tab', { name:/Query-2.sql/ })).toHaveAttribute('aria-selected', 'true')
    await expect(page.getByRole('grid')).toHaveCount(0)
    await page.getByRole('tab', { name:/Query-1.sql/ }).click()
    await expect(page.getByRole('gridcell', { name:'42', exact:true })).toBeVisible()
    page.once('dialog', dialog => dialog.accept())
    await closeFirst.click()
    await page.getByRole('button', { name:'Import JSON', exact:true }).click()
    await page.getByRole('button', { name:'Query', exact:true }).click()
    await expect(page.getByRole('tab', { name:/Query-1.sql/ })).toHaveCount(0)
    await expect(page.locator('.view-lines')).toContainText('SELECT 7;')
    page.once('dialog', dialog => dialog.accept())
    await page.getByRole('button', { name:'Close Query-2.sql', exact:true }).click()
    await page.getByRole('button', { name:'Import JSON', exact:true }).click()
    await page.getByRole('button', { name:'Query', exact:true }).click()
    await expect(page.getByRole('tab', { name:'Query-3.sql', exact:true })).toHaveAttribute('aria-selected', 'true')
    await expect(page.locator('.view-lines')).not.toContainText('SELECT')
    await expect(page.getByRole('grid')).toHaveCount(0)
  } finally { release() }
})

test('query workspace opens lazily and clears documents on reload and workspace switch', async ({ page }) => {
  await setup(page, 'import')
  await expect(page.getByRole('main')).toHaveAccessibleName('Import JSON')
  await expect(page.locator('.monaco-editor')).toHaveCount(0)
  await page.getByRole('button', { name:'Query', exact:true }).click()
  await writeSql(page, 'SELECT 123;')
  await page.reload()
  await expect(page.getByRole('tab', { name:'Query-1.sql', exact:true })).toHaveAttribute('aria-selected', 'true')
  await expect(page.locator('.view-lines')).not.toContainText('123')
  await writeSql(page, 'SELECT 456;')
  await page.getByLabel('Active workspace', { exact:true }).selectOption('project:other')
  await expect(page.getByLabel('Active workspace', { exact:true })).toHaveValue('project:other')
  await expect(page.getByRole('tab', { name:'Query-1.sql', exact:true })).toHaveAttribute('aria-selected', 'true')
  await expect(page.locator('.view-lines')).not.toContainText('456')
})
