import { test, expect, type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

async function setup(page: Page, initialAppearance: unknown = null) {
  let appearance = initialAppearance
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({ json: [{ id: 'dev', name: 'Development', tags: ['DEV'] }] })
    if (path.endsWith('/catalog')) return route.fulfill({ json: { tables: [], views: [], routines: [] } })
    if (path === '/api/queries') return route.fulfill({ json: [{
      targetId: 'dev', targetName: 'Development', result: { columns: ['Id'], rows: [[1]], rowCount: 1, truncated: false },
    }] })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page)
  await page.route('**/api/account/preferences/appearance', route => {
    if (route.request().method() === 'PUT') {
      appearance = route.request().postDataJSON().value
      return route.fulfill({ json: { revision: 'saved' } })
    }
    return route.fulfill({ json: { value: appearance, revision: appearance ? 'saved' : null } })
  })
  await page.goto('/#settings')
  await page.getByRole('tab', { name: 'Appearance', exact: true }).click()
  await expect(page.getByRole('radio', { name: 'Dark', exact: true })).toBeEnabled()
  return () => appearance
}

test('palettes persist across reloads and theme the SQL editor, results, and syntax previews', async ({ page }, testInfo) => {
  test.slow() // three reload + Monaco + query cycles in one test overrun 30s when the suite runs in parallel
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.message))
  const saved = await setup(page)
  for (const palette of [
    { id: 'light', label: 'Light', scheme: 'light', background: '#f8f8f8', editor: 'rgb(255, 255, 255)', text: 'rgb(59, 59, 59)', code: 'rgb(59, 59, 59)' },
    { id: 'forest', label: 'Forest', scheme: 'dark', background: '#002b36', editor: 'rgb(0, 43, 54)', text: 'rgb(195, 211, 212)', code: 'rgb(147, 161, 161)' },
    { id: 'dark', label: 'Dark', scheme: 'dark', background: '#1f1f1f', editor: 'rgb(31, 31, 31)', text: 'rgb(204, 204, 204)', code: 'rgb(204, 204, 204)' },
  ]) {
    await page.getByRole('radio', { name: palette.label, exact: true }).check()
    await expect.poll(saved).toEqual({ palette: palette.id, overrides: {} })
    await page.reload()
    await page.getByRole('tab', { name: 'Appearance', exact: true }).click()
    await expect(page.getByRole('radio', { name: palette.label, exact: true })).toBeChecked()
    await expect(page.locator('html')).toHaveCSS('color-scheme', palette.scheme)
    await expect(page.getByTitle('Page background', { exact: true })).toHaveValue(palette.background)
    await page.screenshot({ path: testInfo.outputPath(`${palette.id}-appearance.png`) })

    await page.getByRole('button', { name: 'Query', exact: true }).click()
    await expect(page.locator('.monaco-editor')).toBeVisible()
    await expect(page.locator('.monaco-editor .monaco-editor-background')).toHaveCSS('background-color', palette.editor)
    await page.getByRole('textbox', { name: 'SQL query editor' }).focus()
    await page.keyboard.insertText("SELECT 1 AS Id; -- Preview")
    await page.getByRole('button', { name: /Run query/ }).click()
    await expect(page.getByRole('gridcell', { name: '1', exact: true })).toHaveCSS('color', palette.text)
    await page.screenshot({ path: testInfo.outputPath(`${palette.id}-query.png`) })
    await page.getByRole('button', { name: 'Settings', exact: true }).click()
    await page.getByRole('tab', { name: 'SQL editor', exact: true }).click()
    await expect(page.locator('.settings-preview')).toHaveCSS('color', palette.code)
    await page.getByRole('tab', { name: 'Appearance', exact: true }).click()
  }
  expect(errors).toEqual([])
})

test('legacy custom colors survive loading, and resets use the selected palette', async ({ page }) => {
  const saved = await setup(page, { '--bg': '#112233', '--accent': '#abcdef', unknown: 'ignored' })
  await expect(page.getByRole('radio', { name: 'Dark', exact: true })).toBeChecked()
  await expect(page.getByTitle('Page background', { exact: true })).toHaveValue('#112233')
  await page.getByRole('button', { name: 'Reset palette colors', exact: true }).click()
  await expect.poll(saved).toEqual({ palette: 'dark', overrides: {} })
  await expect(page.getByTitle('Page background', { exact: true })).toHaveValue('#1f1f1f')

  await page.getByRole('radio', { name: 'Light', exact: true }).check()
  const removedBackground = page.getByTitle('Diff: removed line background', { exact: true })
  await removedBackground.fill('rgba(190, 40, 55, .25)')
  await expect.poll(saved).toEqual({ palette: 'light', overrides: { '--diff-removed-bg': 'rgba(190, 40, 55, .25)' } })
  await page.reload()
  await page.getByRole('tab', { name: 'Appearance', exact: true }).click()
  await expect(removedBackground).toHaveValue('rgba(190, 40, 55, .25)')
  await removedBackground.locator('..').getByRole('button', { name: 'reset', exact: true }).click()
  await expect(removedBackground).toHaveValue('rgba(255, 0, 0, .08)')
  await removedBackground.fill('rgba(190, 40, 55, .4)')
  await page.getByRole('radio', { name: 'Forest', exact: true }).check()
  await expect.poll(saved).toEqual({ palette: 'forest', overrides: {} })
  await expect(page.getByRole('button', { name: 'Reset palette colors', exact: true })).toBeDisabled()
})

test('palette choices fit on small screens and support keyboard selection', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 700 })
  await setup(page)
  await page.getByRole('radio', { name: 'Dark', exact: true }).focus()
  await page.keyboard.press('ArrowRight')
  await expect(page.getByRole('radio', { name: 'Light', exact: true })).toBeChecked()
  await page.keyboard.press('ArrowRight')
  await expect(page.getByRole('radio', { name: 'Forest', exact: true })).toBeChecked()
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390)
})
