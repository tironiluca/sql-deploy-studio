import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets = Array.from({ length:40 }, (_, index) => ({
  id:`target-${index}`, name:`Database ${String(index + 1).padStart(2, '0')}`, tags:['QA'], connectionStringMasked:'Server=sql;Database=app;Password=********',
}))
const migrations = Array.from({ length:40 }, (_, index) => ({
  version:String(index + 1).padStart(4, '0'), file:`${String(index + 1).padStart(4, '0')}_migration.sql`, hasDown:true, modifiedAt:'2026-10-15T12:00:00Z',
}))

async function setup(page:Page) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json:targets })
    if (path === '/api/migrations') return route.fulfill({ json:migrations })
    if (path.endsWith('/catalog')) return route.fulfill({ json:{ tables:[], views:[], routines:[] } })
    if (path === '/api/queries') return route.fulfill({ json:[{
      targetId:targets[0].id, targetName:targets[0].name,
      result:{ columns:['Id', 'Name'], rows:Array.from({ length:300 }, (_, index) => [index + 1, `Row ${index + 1}`]), rowCount:300, truncated:false },
    }] })
    if (path === '/api/auth/me') return route.fulfill({ json:{ name:'Tester', canApprove:true } })
    if (path === '/api/notifications/status') return route.fulfill({ json:{ webhook:false, email:false, events:[] } })
    if (path === '/api/fleet/status') return route.fulfill({ json:{
      migrations, generatedAt:'2026-10-15T12:00:00Z', targets:targets.map(target => ({
        targetId:target.id, targetName:target.name, tags:target.tags, hasHistoryTable:true, pending:migrations.length, drifted:0, orphaned:0,
        cells:Object.fromEntries(migrations.map(migration => [migration.version, { state:'Pending' }])),
      })),
    } })
    return route.fulfill({ json:[] })
  })
  await mockWorkspaceApi(page)
  await page.goto('/')
  await expect(page.getByRole('button', { name:'Favorite Database 01', exact:true })).toBeVisible()
}

async function expectFits(page:Page, selector:string) {
  const size = await page.locator(selector).evaluate(element => ({
    height:element.clientHeight, contentHeight:element.scrollHeight, width:element.clientWidth, contentWidth:element.scrollWidth,
  }))
  expect(size.contentHeight, `${selector} vertical overflow`).toBeLessThanOrEqual(size.height + 1)
  expect(size.contentWidth, `${selector} horizontal overflow`).toBeLessThanOrEqual(size.width + 1)
}

for (const viewport of [{ width:1366, height:768 }, { width:1440, height:900 }]) {
  test(`workspaces fit ${viewport.width}×${viewport.height} and long lists scroll inside their panels`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport)
    await setup(page)
    await expectFits(page, '.connections-page')
    await expectFits(page, '.app-sidebar .sidebar-menu')
    const table = page.getByRole('region', { name:'Saved connections', exact:true })
    expect(await table.evaluate(element => element.scrollHeight > element.clientHeight)).toBe(true)
    await page.getByRole('button', { name:'Favorite Database 40', exact:true }).scrollIntoViewIfNeeded()
    await expect(page.getByRole('button', { name:'Favorite Database 40', exact:true })).toBeInViewport()
    await expectFits(page, '.app-content')
    await page.screenshot({ path:testInfo.outputPath('connections-viewport.png') })

    const pages = [
      ['migrations', '.migrations-page'], ['deploy', '.deploy-page'], ['history', '.app-content > .card'],
      ['pipelines', '.pipelines-page'], ['fleet', '.fleet-page'], ['query', '.query-studio'], ['mcp', '.mcp-page'],
    ] as const
    for (const [id, selector] of pages) {
      await page.evaluate(id => { window.location.hash = id }, id)
      await expect(page.locator('.app-content')).toHaveAttribute('data-page', id)
      await expectFits(page, selector)
      await expectFits(page, '.app-content')
      if (id === 'deploy') await expectFits(page, '.deploy-sidebar')
      if (id === 'pipelines') {
        const submit=page.getByRole('region',{name:'Pipeline setup',exact:true}).getByRole('button',{name:'Create pipeline',exact:true})
        await submit.scrollIntoViewIfNeeded()
        await expect(submit).toBeInViewport()
      }
      if (id === 'query') {
        await expect(page.locator('.monaco-editor')).toBeVisible()
        await page.getByRole('textbox', { name:'SQL query editor' }).focus()
        await page.keyboard.press('Control+a')
        await page.keyboard.insertText('SELECT 1;')
        await page.getByRole('button', { name:/Run query/ }).click()
        await expect(page.getByRole('grid')).toBeVisible()
        await expectFits(page, '.query-main')
        await expectFits(page, '.query-grid-panel')
        await expect(page.getByText('300 / 300 rows', { exact:true })).toBeInViewport()
        await page.locator('.query-grid-scroll').evaluate(element => { element.scrollTop = element.scrollHeight })
        await expect(page.getByRole('gridcell', { name:'Row 300', exact:true })).toBeInViewport()
      }
      await page.screenshot({ path:testInfo.outputPath(`${id}-viewport.png`) })
    }
    expect(await page.evaluate(() => ({ width:document.documentElement.scrollWidth, height:document.documentElement.scrollHeight })))
      .toEqual({ width:viewport.width, height:viewport.height })
  })
}

test('settings sections work with the keyboard and preserve drafts while fitting the window', async ({ page }) => {
  await page.setViewportSize({ width:1366, height:768 })
  await setup(page)
  await page.getByRole('button', { name:'Settings', exact:true }).click()
  await expectFits(page, '.settings-page')
  const appearance = page.getByRole('tab', { name:'Appearance', exact:true })
  await appearance.focus()
  await page.keyboard.press('ArrowRight')
  await expect(page.getByRole('tab', { name:'SQL editor', exact:true })).toBeFocused()
  await expect(page.getByLabel('Color theme', { exact:true })).toBeVisible()
  await page.getByRole('tab', { name:'Projects and sharing', exact:true }).click()
  await page.getByLabel('New project name', { exact:true }).fill('Unsaved project')
  await page.getByRole('tab', { name:'Repository credentials', exact:true }).click()
  await expect(page.getByLabel('Repository credential URL', { exact:true })).toBeVisible()
  await page.getByRole('tab', { name:'Projects and sharing', exact:true }).click()
  await expect(page.getByLabel('New project name', { exact:true })).toHaveValue('Unsaved project')
  await page.keyboard.press('End')
  await expect(page.getByRole('tab', { name:'CI automation', exact:true })).toBeFocused()
  await page.keyboard.press('ArrowLeft')
  await expect(page.getByRole('tab', { name:'Notifications', exact:true })).toBeFocused()
  await expect(page.getByRole('button', { name:'Send a test notification' })).toBeVisible()
  await expectFits(page, '.settings-page')
  await expectFits(page, '.app-content')
})

test('small screens keep expanded forms and every setting reachable', async ({ page }) => {
  await page.setViewportSize({ width:390, height:600 })
  await setup(page)
  await page.getByRole('button', { name:'Add connection', exact:true }).click()
  await page.getByRole('button', { name:'Build from connection details', exact:true }).click()
  await expect(page.getByLabel('Server', { exact:true })).toBeVisible()
  await page.getByRole('button', { name:'Add', exact:true }).scrollIntoViewIfNeeded()
  await expect(page.getByRole('button', { name:'Add', exact:true })).toBeInViewport()
  await page.evaluate(() => { window.location.hash = 'settings' })
  await page.getByRole('tab', { name:'SQL editor', exact:true }).click()
  await page.getByRole('button', { name:'Reset all preferences to defaults' }).click()
  await expectFits(page, '.app-content')
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390)
})
