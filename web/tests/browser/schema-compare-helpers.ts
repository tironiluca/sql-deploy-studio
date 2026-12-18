import { expect, type Page } from '@playwright/test'

/** Opens the Options flyout (and optionally one of its tabs); a no-op when it is already open. */
export async function openOptions(page:Page, tab?:string) {
  const dialog = page.getByRole('dialog', {name:'Schema Compare options'})
  if (!(await dialog.isVisible())) await page.getByRole('button', {name:'Options', exact:true}).click()
  await expect(dialog).toBeVisible()
  if (tab) await dialog.getByRole('tab', {name:tab}).click()
  return dialog
}

/** Selects a tab of the bottom panel (Update script, Constraint names, Column order, Migration draft). */
export async function openPanel(page:Page, name:string|RegExp) {
  const tab = page.getByRole('tab', {name})
  await expect(tab).toBeVisible()
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click()
  await expect(tab).toHaveAttribute('aria-selected', 'true')
}

/** Picks which database the generated adjustment script changes. */
export async function chooseSide(page:Page, side:'Source'|'Destination') {
  await page.getByRole('radiogroup', {name:'Side to change'}).getByRole('radio', {name:new RegExp('^' + side)}).check()
}
