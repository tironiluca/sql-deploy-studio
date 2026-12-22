import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

// The middle grays are the hardest to write on.
const colors = ['#FFFFFF', '#000000', '#777777', '#767676', '#FFFF00', '#0000FF', '#FF0000', '#1F7A1F']
const targets = colors.map((headerColor, index) => ({
  id: `entry-${index}`, name: `Orders ${index}`, tags: ['DEV'], environment: index % 2 ? 'Production' : 'Test', connectionStringMasked: '********',
  connectionContext: { entryId: `profile-${index}`, profileName: `Login ${index}`, server: index < 6 ? 'db-east' : 'db-west', database: 'orders', headerColor },
}))

async function setup(page: Page, theme: string) {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json: targets })
    if (path.endsWith('/catalog')) return route.fulfill({ json: { tables: [], views: [], routines: [] } })
    if (path === '/api/queries') return route.fulfill({ json: route.request().postDataJSON().targetIds.map((id: string, index: number) => {
      const target = targets.find(t => t.id === id)!
      return { targetId: id, targetName: target.name, connectionContext: target.connectionContext, ...(index % 2 ? { error: 'Example failure' } : { result: { columns: ['Id'], rows: [[1]], rowCount: 1, truncated: false } }) }
    }) })
    return route.fulfill({ json: [] })
  })
  return await mockWorkspaceApi(page, null, { appearance: { palette: theme } })
}

// The contrast ratio, as WCAG defines it, of every text drawn on an entry's own color.
async function measure(page: Page) {
  return await page.evaluate(colors => {
    const parse = (value: string) => value.match(/[\d.]+/g)!.map(Number)
    const luminance = (rgb: number[]) => { const [r, g, b] = rgb.map(v => v / 255).map(v => v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4); return 0.2126 * r + 0.7152 * g + 0.0722 * b }
    const own = new Set(colors.map(c => [1, 3, 5].map(i => parseInt(c.slice(i, i + 2), 16)).join()))
    const found: { text: string, ratio: number, background: string }[] = []
    for (const element of document.querySelectorAll<HTMLElement>('[style*="background-color"]')) {
      const background = parse(getComputedStyle(element).backgroundColor)
      if (!own.has(background.slice(0, 3).join()) || !element.checkVisibility()) continue
      const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT)
      while (walker.nextNode()) {
        const text = walker.currentNode.textContent!.trim(); const parent = walker.currentNode.parentElement!
        if (!text) continue
        const style = getComputedStyle(parent); let opacity = 1
        for (let e: HTMLElement | null = parent; e; e = e.parentElement) opacity *= Number(getComputedStyle(e).opacity)
        const surface = parse(style.backgroundColor)[3] === 0 || parent === element ? background : parse(style.backgroundColor)
        const color = parse(style.color).slice(0, 3).map((v, i) => v * opacity + surface[i] * (1 - opacity))
        const [a, b] = [luminance(color), luminance(surface.slice(0, 3))].sort((x, y) => y - x)
        found.push({ text, ratio: Math.round((a + 0.05) / (b + 0.05) * 100) / 100, background: style.backgroundColor === 'rgba(0, 0, 0, 0)' ? element.style.backgroundColor : style.backgroundColor })
      }
    }
    return found
  }, colors)
}

async function expectReadable(page: Page, atLeast: number) {
  const texts = await measure(page)
  expect(texts.length).toBeGreaterThanOrEqual(atLeast)
  expect(texts.filter(entry => entry.ratio < 4.5)).toEqual([])
}

for (const theme of ['light', 'dark']) for (const width of [1366, 390]) {
  test(`entries stay grouped, findable and readable in the ${theme} theme at ${width} pixels`, async ({ page }, testInfo) => {
    test.slow() // loads the SQL editor
    await page.setViewportSize({ width, height: 844 })
    const preferences = await setup(page, theme)
    await page.goto('/')
    await expect(page.locator('html')).toHaveCSS('color-scheme', theme)
    const rows = page.getByRole('row').filter({ hasText: 'Orders' })
    await expect(rows).toHaveCount(colors.length)
    await expectReadable(page, colors.length)

    await page.getByLabel('Group by server', { exact: true }).check()
    await expect(page.getByRole('button', { name: '▾ db-east (6)', exact: true })).toBeVisible()
    await page.getByRole('button', { name: 'Favorite Orders 7', exact: true }).click()
    await page.getByPlaceholder('Search connections…').fill('db-west')
    await expect(rows).toHaveCount(2)
    await expect(page.getByRole('button', { name: '▾ db-west (2)', exact: true })).toBeVisible()
    await expect.poll(() => preferences.get('connection-favorites')?.value).toEqual(['entry-7'])
    await page.reload()
    await expect(page.getByRole('button', { name: '▾ db-west (2)', exact: true })).toBeVisible()
    await page.getByLabel('Show my favorites only', { exact: true }).check()
    await expect(rows).toHaveCount(1)
    await expect(rows).toContainText('Orders 7 · Login 7 · db-west / orders')
    await expectReadable(page, 1)
    await page.screenshot({ path: testInfo.outputPath('connections.png') })

    // White and black entries of one server, one of them failing.
    await page.goto('/#query')
    await expect(page.locator('.monaco-editor')).toBeVisible({ timeout: 20000 })
    for (const name of ['Orders 0', 'Orders 1']) await page.getByRole('checkbox', { name: new RegExp(name) }).check()
    await page.getByRole('textbox', { name: 'SQL query editor' }).focus()
    await page.keyboard.press('Control+a'); await page.keyboard.insertText('SELECT 1 AS Id'); await page.keyboard.press('Escape')
    await page.getByRole('button', { name: /Run query/ }).click()
    for (const [index, background] of ['rgb(255, 255, 255)', 'rgb(0, 0, 0)'].entries()) {
      const tab = page.getByRole('tab', { name: new RegExp(`Orders ${index}`) })
      await tab.click()
      await expect(tab).toHaveCSS('background-color', background)
      await expect(page.getByRole('tabpanel', { name: new RegExp(`Orders ${index} · Login ${index} · db-east`) })).toBeVisible()
      await expectReadable(page, 2)
    }
    await page.screenshot({ path: testInfo.outputPath('query.png') })
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
  })
}
