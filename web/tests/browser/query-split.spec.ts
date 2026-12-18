import { test, expect, type Locator, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = [
  { id:'dev', name:'Development', tags:['DEV'], connectionStringMasked:'Server=dev' },
  { id:'test', name:'Testing', tags:['QA'], connectionStringMasked:'Server=test' },
]
async function setup(page:Page) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json:targets })
    if (path.endsWith('/catalog')) return route.fulfill({ json:{ tables:[], views:[], routines:[] } })
    if (path === '/api/queries') {
      const { targetIds, sql } = route.request().postDataJSON()
      return route.fulfill({ json:targetIds.map((id:string) => ({ targetId:id, targetName:targets.find(target => target.id === id)!.name,
        result:{ columns:['SQL'], rows:[[sql]], rowCount:1 } })) })
    }
    return route.fulfill({ json:[] })
  })
  await mockWorkspaceApi(page)
  await page.goto('/#query')
  await expect(page.getByRole('checkbox', { name:'Development DEV' })).toBeChecked()
}
const pane = (page:Page, number:number) => page.getByRole('region', { name:`Query-${number}.sql`, exact:true })
async function writeSql(page:Page, pane:Locator, sql:string) {
  await pane.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+a')
  await page.keyboard.insertText(sql)
  await page.keyboard.press('Escape')
}

test('side by side documents execute independently on their own connections, including concurrent runs', async ({ page }, testInfo) => {
  const errors:string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await setup(page)
  await page.getByRole('button', { name:'Show tabs side by side' }).click()
  await expect(pane(page, 1)).toBeVisible()
  await expect(pane(page, 2)).toBeVisible()
  const left = (await pane(page, 1).boundingBox())!
  const right = (await pane(page, 2).boundingBox())!
  expect(right.x).toBeGreaterThanOrEqual(left.x + left.width)
  await writeSql(page, pane(page, 1), 'SELECT 11;')
  let release!:() => void
  const pending = new Promise<void>(resolve => { release = resolve })
  await page.route('**/api/queries', async route => {
    const { targetIds, sql } = route.request().postDataJSON()
    if (sql === 'SELECT 11;') await pending
    await route.fulfill({ json:targetIds.map((id:string) => ({ targetId:id, targetName:targets.find(target => target.id === id)!.name,
      result:{ columns:['SQL'], rows:[[sql]], rowCount:1 } })) })
  })
  try {
    const first = page.waitForRequest(request => request.url().endsWith('/api/queries'))
    await page.keyboard.press('Control+Enter')
    expect((await first).postDataJSON()).toMatchObject({ targetIds:['dev'], sql:'SELECT 11;' })
    await writeSql(page, pane(page, 2), 'SELECT 22;')
    await page.getByRole('checkbox', { name:'Development DEV' }).uncheck()
    await page.getByRole('checkbox', { name:'Testing QA' }).check()
    await expect(pane(page, 1).getByRole('region', { name:'Query execution connections' })).toContainText('Development')
    await expect(pane(page, 2).getByRole('region', { name:'Query execution connections' })).toContainText('Testing')
    const second = page.waitForRequest(request => request.url().endsWith('/api/queries'))
    await page.getByRole('button', { name:/Run query/ }).click()
    expect((await second).postDataJSON()).toMatchObject({ targetIds:['test'], sql:'SELECT 22;' })
    await expect(pane(page, 2).getByRole('gridcell', { name:'SELECT 22;', exact:true })).toBeVisible()
    await expect(pane(page, 1).getByText('Executing query…', { exact:true })).toBeVisible()
    release()
    await expect(pane(page, 1).getByRole('gridcell', { name:'SELECT 11;', exact:true })).toBeVisible()
    await expect(pane(page, 2).getByRole('gridcell', { name:'SELECT 22;', exact:true })).toBeVisible()
    await pane(page, 1).getByRole('button', { name:'Hide results panel' }).click()
    await expect(pane(page, 1).getByRole('grid')).toHaveCount(0)
    await expect(pane(page, 2).getByRole('grid')).toBeVisible()
    await page.keyboard.press('Control+j')
    await expect(pane(page, 1).getByRole('grid')).toBeVisible()
    await page.screenshot({ path:testInfo.outputPath('query-side-by-side.png') })
    expect(errors).toEqual([])
  } finally { release() }
})

test('splitting, replacing, merging and closing panes preserve SQL, selection, undo and results', async ({ page }) => {
  const errors:string[] = []
  page.on('pageerror', error => errors.push(error.message))
  await setup(page)
  await writeSql(page, pane(page, 1), 'SELECT 1;')
  await page.keyboard.press('Control+End')
  await page.keyboard.insertText('\nSELECT 2;')
  await page.keyboard.press('Escape')
  await page.keyboard.press('Home')
  await page.keyboard.press('Shift+End')
  await page.keyboard.press('F5')
  await expect(pane(page, 1).getByRole('grid')).toBeVisible()
  await page.getByRole('button', { name:'Show tabs side by side' }).click()
  await writeSql(page, pane(page, 2), 'SELECT 3;')
  await page.keyboard.press('Control+Enter')
  await expect(pane(page, 2).getByRole('grid')).toBeVisible()
  await page.getByRole('button', { name:'New SQL query', exact:true }).click()
  await expect(pane(page, 1)).toBeVisible()
  await expect(pane(page, 3)).toBeVisible()
  await page.getByRole('tab', { name:/Query-2.sql/ }).click()
  await expect(pane(page, 1)).toBeVisible()
  await expect(pane(page, 2).getByRole('grid')).toBeVisible()
  await page.getByRole('button', { name:'Show tabs side by side' }).click()
  await expect(pane(page, 1)).toHaveCount(0)
  await expect(pane(page, 2).getByRole('grid')).toBeVisible()
  await page.getByRole('tab', { name:/Query-1.sql/ }).click()
  await expect(pane(page, 1).locator('.view-lines')).toContainText('SELECT 2;')
  await pane(page, 1).getByRole('textbox', { name:'SQL query editor' }).focus()
  const selection = page.waitForRequest(request => request.url().endsWith('/api/queries'))
  await page.keyboard.press('Control+Enter')
  expect((await selection).postDataJSON().sql).toBe('SELECT 2;')
  await expect(pane(page, 1).getByRole('gridcell', { name:'SELECT 2;', exact:true })).toBeVisible()
  await page.keyboard.press('Control+z')
  await expect(pane(page, 1).locator('.view-lines')).not.toContainText('SELECT 2;')
  await expect(pane(page, 1).getByRole('grid')).toBeVisible()
  await page.getByRole('button', { name:'Show tabs side by side' }).click()
  page.once('dialog', dialog => dialog.accept())
  await page.getByRole('button', { name:'Close Query-1.sql', exact:true }).click()
  await expect(pane(page, 3)).toBeVisible()
  await expect(pane(page, 2)).toBeVisible()
  await page.getByRole('button', { name:'Close Query-3.sql', exact:true }).click()
  await expect(page.getByRole('button', { name:'Show tabs side by side' })).toHaveAttribute('aria-pressed', 'false')
  await expect(pane(page, 2).getByRole('grid')).toBeVisible()
  await expect(pane(page, 2).getByRole('textbox', { name:'SQL query editor' })).toBeFocused()
  expect(errors).toEqual([])
})

test('split layout resizes, survives navigation, and stacks without overflow on a narrow screen', async ({ page }, testInfo) => {
  await setup(page)
  await page.getByRole('button', { name:'Show tabs side by side' }).click()
  const resize = page.getByRole('separator', { name:'Resize query panes' })
  await resize.focus()
  await page.keyboard.press('ArrowLeft')
  await expect(resize).toHaveAttribute('aria-valuenow', '45')
  await page.getByRole('button', { name:'Dashboard', exact:true }).click()
  await page.getByRole('button', { name:'Query', exact:true }).click()
  await expect(pane(page, 1)).toBeVisible()
  await expect(pane(page, 2)).toBeVisible()
  await expect(resize).toHaveAttribute('aria-valuenow', '45')
  await page.setViewportSize({ width:390, height:844 })
  await expect(resize).toBeHidden()
  const top = (await pane(page, 1).boundingBox())!
  const bottom = (await pane(page, 2).boundingBox())!
  expect(bottom.y).toBeGreaterThanOrEqual(top.y + top.height)
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390)
  await pane(page, 2).scrollIntoViewIfNeeded()
  await expect(pane(page, 2).locator('.monaco-editor')).toBeVisible()
  await writeSql(page, pane(page, 2), 'SELECT 2;')
  await page.keyboard.press('Control+Enter')
  await expect(pane(page, 2).getByRole('gridcell', { name:'SELECT 2;', exact:true })).toBeVisible()
  await page.screenshot({ path:testInfo.outputPath('query-split-mobile.png'), fullPage:true })
})
