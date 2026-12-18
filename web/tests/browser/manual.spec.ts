import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect } from '@playwright/test'

test.beforeEach(async ({ page }) => {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/me') return route.fulfill({ json: { name: 'Tester', canApprove: false } })
    if (path === '/api/settings/notifications') return route.fulfill({ json: {} })
    return route.fulfill({ json: [] })
  })
  await mockWorkspaceApi(page)
})

test('the manual opens on the current section, browses other sections and closes with Escape', async ({ page }) => {
  await page.goto('/#deploy')
  await page.getByRole('button', { name: 'Manual', exact: true }).click()
  const manual = page.getByRole('dialog', { name: 'Manual' })
  await expect(manual.getByRole('heading', { level: 3, name: 'Deploy' })).toBeVisible()
  await expect(manual.getByLabel('Section')).toHaveValue('deploy')
  await expect(manual.getByRole('heading', { level: 4, name: 'How to use it' })).toBeVisible()
  await expect(manual.getByRole('button', { name: /^Go to / })).toHaveCount(0)

  await manual.getByLabel('Section').selectOption('approvals')
  await expect(manual.getByRole('heading', { level: 3, name: 'Approvals' })).toBeVisible()
  await manual.getByLabel('Section').selectOption('start')
  await expect(manual.getByRole('heading', { level: 3, name: 'Getting started' })).toBeVisible()

  await manual.getByLabel('Section').selectOption('approvals')
  await manual.getByRole('button', { name: 'Go to Approvals' }).click()
  await expect(manual).toBeHidden()
  await expect(page).toHaveURL(/#approvals$/)

  await page.getByRole('button', { name: 'Manual', exact: true }).click()
  await expect(manual.getByLabel('Section')).toHaveValue('approvals')
  await page.keyboard.press('Escape')
  await expect(manual).toBeHidden()
})

test('the manual button stays reachable on a narrow screen', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 800 })
  await page.goto('/#history')
  const button = page.getByRole('button', { name: 'Manual', exact: true })
  await expect(button).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await button.click()
  const manual = page.getByRole('dialog', { name: 'Manual' })
  await expect(manual.getByRole('heading', { level: 3, name: 'History' })).toBeVisible()
  await manual.getByRole('button', { name: 'Close manual' }).click()
  await expect(manual).toBeHidden()
})
