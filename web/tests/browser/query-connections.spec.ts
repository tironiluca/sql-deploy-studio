import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = Array.from({ length:36 }, (_, index) => ({
  id:`connection-${index}`, name:`APP_${String(index).padStart(2, '0')}_QA`, tags:['APP', index < 3 ? 'EAST' : 'WEST', 'QA'], connectionStringMasked:'********',
  connectionContext:{ entryId:`entry-${index}`, profileName:index < 3 ? 'Personal QA' : 'Default', server:index < 3 ? '192.0.2.25\\app_prod' : 'db-west.example.test\\sql2022', database:`APP_${index < 3 ? 'EAST' : 'WEST'}_Clone_${index}`, headerColor:'#336699' },
}))

async function setup(page:Page) {
  await mockWorkspaceApi(page)
  await page.route('**/api/targets', route => route.fulfill({ json:targets }))
  await page.route('**/api/explorer/**/catalog', route => route.fulfill({ json:{ tables:Array.from({ length:328 }, (_, index) => ({ schema:'dbo', name:`Table_${index}`, columnCount:4 })), views:[], routines:[] } }))
  await page.route('**/api/queries', route => route.fulfill({ json:route.request().postDataJSON().targetIds.map((id:string) => ({ targetId:id, targetName:targets.find(target => target.id === id)!.name, result:{ columns:['Value'], rows:[[1]], rowCount:1 } })) }))
  await page.goto('/#query')
  await expect(page.getByRole('checkbox', { name:'APP_00_QA APP EAST QA', exact:true })).toBeChecked()
  await expect(page.locator('.monaco-editor')).toBeVisible()
}

test('filtered bulk selection preserves hidden targets and executes exactly the visible selection summary', async ({ page }) => {
  await setup(page)
  const search = page.getByRole('searchbox', { name:'Search query connections' })
  await search.fill('Default')
  await expect(page.getByText('33 of 36 shown · 1 selected', { exact:true })).toBeVisible()
  await search.fill('east   PERSONAL 192.0.2.25')
  await expect(page.getByText('3 of 36 shown · 1 selected', { exact:true })).toBeVisible()
  await search.fill('APP_EAST_Clone_1')
  await page.getByRole('button', { name:'Select shown', exact:true }).click()
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('APP_00_QA, APP_01_QA')
  await search.fill('no matching connection')
  await expect(page.getByText('No connections match your filters.', { exact:true })).toBeVisible()
  await expect(page.getByRole('button', { name:'Select shown', exact:true })).toBeDisabled()
  await page.getByRole('button', { name:'Reset filters' }).click()
  await page.getByRole('checkbox', { name:'Selected only', exact:true }).check()
  await expect(page.locator('.query-connection')).toHaveCount(2)
  await page.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+a')
  await page.keyboard.insertText('SELECT 1')
  await page.getByRole('button', { name:'Explorer', exact:false }).click()
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('2 selected')
  const request = page.waitForRequest(request => request.url().endsWith('/api/queries'))
  await page.getByRole('button', { name:/Run query/ }).click()
  expect((await request).postDataJSON().targetIds).toEqual(['connection-0', 'connection-1'])
  await page.getByRole('button', { name:'Change connections', exact:true }).click()
  await expect(page.getByRole('tab', { name:/^Connections/ })).toBeFocused()
  await expect(page.getByRole('checkbox', { name:'APP_01_QA APP EAST QA', exact:true })).toBeChecked()
  await expect(page.getByRole('checkbox', { name:'Selected only', exact:true })).toBeChecked()
})

test('browsing schemas, favorites, and reload keep execution selection explicit', async ({ page }) => {
  await setup(page)
  await expect(page.getByRole('button', { name:'Favorite APP_01_QA', exact:true })).toBeEnabled()
  await page.getByRole('button', { name:'Favorite APP_01_QA', exact:true }).click()
  await page.getByRole('checkbox', { name:'Favorites only', exact:true }).check()
  await expect(page.locator('.query-connection')).toHaveCount(1)
  await page.getByRole('button', { name:'Browse objects for APP_01_QA', exact:true }).click()
  await expect(page.getByRole('tab', { name:'Objects', exact:true })).toBeFocused()
  await expect(page.getByLabel('Suggestions database')).toHaveValue('connection-1')
  await expect(page.getByLabel('Insert dbo.Table_0', { exact:true })).toBeVisible()
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('APP_00_QA')
  await expect(page.getByRole('region', { name:'Query execution connections' })).not.toContainText('APP_01_QA')
  await page.getByRole('tab', { name:'Objects', exact:true }).press('ArrowLeft')
  await expect(page.getByRole('tab', { name:/^Connections/ })).toBeFocused()
  await expect(page.locator('.query-connection')).toHaveCount(1)
  await page.getByRole('button', { name:'Clear', exact:true }).click()
  await page.getByRole('button', { name:'Reload connections', exact:true }).click()
  await expect(page.getByRole('button', { name:'Reload connections', exact:true })).toBeEnabled()
  await expect(page.getByRole('region', { name:'Query execution connections' })).toContainText('0 selected')
  await expect(page.getByRole('button', { name:/Run query/ })).toBeDisabled()
  await page.reload()
  await expect(page.getByRole('button', { name:'Unfavorite APP_01_QA', exact:true })).toHaveAttribute('aria-pressed', 'true')
})

test('long connection and object lists use the full sidebar with a single scrolling list at desktop and mobile sizes', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('query-sidebar-width', '210'))
  await setup(page)
  await expect(page.getByRole('separator', { name:'Resize object explorer', exact:true })).toHaveAttribute('aria-valuenow', '300')
  for (const viewport of [{ width:1605, height:1248 }, { width:1280, height:800 }, { width:390, height:844 }]) {
    await page.setViewportSize(viewport)
    await page.getByRole('tab', { name:/^Connections/ }).click()
    const workspaceTop = await page.locator('.query-studio').evaluate(workspace => workspace.getBoundingClientRect().top)
    expect(workspaceTop).toBeLessThan(150)
    const geometry = await page.locator('.query-sidebar').evaluate(sidebar => {
      const list = sidebar.querySelector('.query-connections')!
      return { sidebarHasOverflow:sidebar.scrollHeight > sidebar.clientHeight + 1, listHeight:list.clientHeight, listScrolls:list.scrollHeight > list.clientHeight,
        pageHasOverflow:document.documentElement.scrollWidth > window.innerWidth }
    })
    expect(geometry.sidebarHasOverflow).toBe(false)
    expect(geometry.listHeight).toBeGreaterThanOrEqual(viewport.width > 700 ? 240 : 120)
    expect(geometry.listScrolls).toBe(true)
    expect(geometry.pageHasOverflow).toBe(false)
    await page.screenshot({ path:`test-results/query-connections-${viewport.width}.png`, fullPage:true })
    await page.getByRole('tab', { name:'Objects', exact:true }).click()
    await expect(page.getByLabel('Insert dbo.Table_0', { exact:true })).toBeVisible()
    expect(await page.locator('.query-sidebar').evaluate(sidebar => sidebar.scrollHeight <= sidebar.clientHeight + 1)).toBe(true)
    expect(await page.locator('.query-object-list').evaluate(list => list.scrollHeight > list.clientHeight)).toBe(true)
    await page.screenshot({ path:`test-results/query-objects-${viewport.width}.png`, fullPage:true })
  }
})

test('execution summary leaves results and grid controls visible on laptop screens', async ({ page }) => {
  await setup(page)
  await page.getByRole('textbox', { name:'SQL query editor' }).focus()
  await page.keyboard.press('Control+a')
  await page.keyboard.insertText('SELECT 1')
  await page.getByRole('button', { name:/Run query/ }).click()
  await expect(page.getByRole('grid')).toBeVisible()
  for (const viewport of [{ width:1366, height:768 }, { width:1440, height:900 }]) {
    await page.setViewportSize(viewport)
    for (const selector of ['.app-content', '.query-main', '.query-grid-panel']) {
      await expect.poll(() => page.locator(selector).evaluate(element => element.scrollHeight - element.clientHeight), { message:`${selector} fits ${viewport.width}` }).toBeLessThanOrEqual(1)
    }
    await expect(page.getByRole('searchbox', { name:'Filter Value' })).toBeInViewport()
    await expect(page.getByText('1 cell selected', { exact:false })).toBeInViewport()
    await page.screenshot({ path:`test-results/query-results-${viewport.width}.png` })
  }
})
