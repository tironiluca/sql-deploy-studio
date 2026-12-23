import { expect, test as base, type Page } from '@playwright/test'

// Every test also checks that the page only loads its own static files and reports no errors.
const site = 'http://127.0.0.1:5182/sql-deploy-studio/'
const test = base.extend<{ page:Page }>({
  page:async ({ page }, use) => {
    const problems:string[] = []
    page.on('request', request => {
      const url = request.url()
      if (/^(data|blob):/.test(url)) return
      if (!url.startsWith(site) || request.method() !== 'GET' || /\/(api|hubs)\//.test(url)) problems.push(`${request.method()} ${url}`)
    })
    page.on('response', response => { if (response.status() >= 400) problems.push(`${response.status()} ${response.url()}`) })
    page.on('pageerror', error => problems.push(error.message))
    page.on('console', message => { if (message.type() === 'error') problems.push(message.text()) })
    await use(page)
    expect(problems).toEqual([])
  },
})
const workspace = (page:Page) => page.getByRole('combobox', { name:'Workspace' })
async function open(page:Page, hash:string) {
  await page.goto(`./demo/#${hash}`)
  await expect(workspace(page)).toBeVisible()
}
const menu = (page:Page) => page.getByRole('navigation', { name:'Main navigation' })
const navigate = (page:Page, name:string) => menu(page).getByRole('button', { name, exact:true }).click()
const fits = async (page:Page) => expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0)
async function openSavedQuery(page:Page, name:string) {
  await page.getByText('Saved query library', { exact:true }).click()
  await page.getByRole('combobox', { name:'Saved query', exact:true }).selectOption({ label:name })
  await page.getByRole('button', { name:'Open saved query', exact:true }).click()
}

test('landing page and assets work from the GitHub project subpath', async ({ page }) => {
  await page.goto('./')
  await expect(page.getByRole('heading', { level:1 })).toBeVisible()
  await expect(page.locator('.product-frame img')).toHaveJSProperty('complete', true)
  expect(await page.locator('.product-frame img').evaluate((image:HTMLImageElement) => image.naturalWidth)).toBeGreaterThan(0)
  expect((await page.request.get('./images/product-preview.png')).ok()).toBe(true)
  for (const [link, title] of [['Try result comparison', 'Query'], ['Inspect a schema change', 'Schema Compare'], ['Walk through a rollout', 'Deploy']]) {
    await page.getByRole('link', { name:link }).click()
    await expect(page).toHaveTitle(`${title} · SQL Deploy`)
    await page.getByRole('link', { name:'Product website' }).click()
    await expect(page).toHaveURL(site)
  }
  await page.getByRole('link', { name:'Try interactive demo' }).click()
  await expect(page).toHaveTitle('Query · SQL Deploy')
  expect(await page.locator('.app-icon').first().evaluate((image:HTMLImageElement) => image.naturalWidth)).toBeGreaterThan(0)
})

test('the demo shows the pages it has data for and says that it is a demo', async ({ page }) => {
  await open(page, 'query')
  await expect(menu(page).getByRole('button')).toHaveText(['Query', 'Fleet', 'Deploy', 'Approvals', 'History', 'Schema Compare', 'Schema Snapshots'])
  const notice = page.getByRole('complementary', { name:'About this demo' })
  await expect(notice).toContainText('No database is connected.')
  await notice.getByText('What to try', { exact:true }).click()
  await notice.getByRole('link', { name:'Approvals', exact:true }).click()
  await expect(page.getByRole('heading', { name:'Pending Approvals' })).toBeVisible()
  await expect(notice.getByRole('link', { name:'Approvals', exact:true })).toBeHidden()
})

base('the content security policy refuses requests that leave the page', async ({ page }) => {
  const contacted:string[] = []
  await open(page, 'fleet')
  page.on('response', response => contacted.push(response.url()))
  const refused = await page.evaluate(() => new Promise<string>(resolve => {
    document.addEventListener('securitypolicyviolation', event => resolve(event.effectiveDirective))
    const request = new XMLHttpRequest()
    request.onload = () => resolve('loaded')
    request.open('GET', '../robots.txt')
    request.send()
  }))
  expect(refused).toBe('connect-src')
  expect(contacted).toEqual([])
})

test('a saved query compares two connections by key', async ({ page }) => {
  await open(page, 'query')
  await openSavedQuery(page, 'Inventory by id (compare two connections)')
  await page.getByRole('button', { name:'Compare mode', exact:true }).click()
  await page.getByRole('checkbox', { name:/^Testing/ }).check()
  await page.getByRole('button', { name:/Run comparison/ }).click()
  await page.getByText(/^Key columns \(/).click()
  await page.getByRole('group', { name:'Comparison key columns' }).getByRole('checkbox', { name:'id', exact:true }).check()
  await page.getByText(/^Key columns \(/).click()
  const summary = page.getByRole('status', { name:'Difference summary' })
  for (const text of ['+ 1 added', '− 1 removed', '1 changed', '6 unchanged']) await expect(summary).toContainText(text)
  await page.screenshot({ path:'test-results/pages-demo-query.png' })
})

test('typed SQL changes the sample data until the demo is reset', async ({ page }) => {
  await open(page, 'query')
  const editor = page.getByRole('textbox', { name:'SQL query editor' })
  const run = async (sql:string) => {
    await editor.focus()
    await page.keyboard.press('Control+a')
    await page.keyboard.insertText(sql)
    await page.keyboard.press('Escape')
    await page.getByRole('button', { name:/Run query/ }).click()
  }
  await run("UPDATE dbo.inventory SET item = 'Fountain pens' WHERE id = 1; SELECT item FROM dbo.inventory WHERE id = 1;")
  await expect(page.getByRole('gridcell', { name:'Fountain pens', exact:true })).toBeVisible()
  await run('MERGE dbo.inventory')
  await expect(page.getByText(/is not available in this browser demo/).first()).toBeVisible()
  await page.getByRole('button', { name:'Reset demo' }).click()
  await expect(page.getByText('Ready when you are')).toBeVisible()
  await run('SELECT item FROM dbo.inventory WHERE id = 1;')
  await expect(page.getByRole('gridcell', { name:'Pencils', exact:true })).toBeVisible()
})

test('a schema difference is saved as a migration, approved, deployed and shown in history and fleet', async ({ page }) => {
  await open(page, 'schemaCompare')
  await page.getByRole('button', { name:'Compare schemas', exact:true }).click()
  await page.getByRole('checkbox', { name:'Include dbo.inventory in script' }).uncheck()
  await page.screenshot({ path:'test-results/pages-demo-schema.png' })
  await page.getByRole('button', { name:'Save as migration… (1)' }).click()
  const draft = page.getByRole('region', { name:'Migration draft' })
  await draft.getByLabel('File name').fill('004_stock_by_warehouse.sql')
  await draft.getByRole('button', { name:'Save as migration' }).click()
  await draft.getByRole('button', { name:'Open in Deploy' }).click()
  await expect(page.getByRole('checkbox', { name:/004_stock_by_warehouse/ })).toBeChecked()
  while (!await page.getByRole('button', { name:'Request approval', exact:true }).isEnabled()) {
    const testing = page.getByRole('checkbox', { name:/^Testing/ })
    if (await testing.isVisible()) await testing.check()
    else await page.getByRole('button', { name:/^Next: / }).click()
  }
  await page.getByRole('button', { name:'Request approval', exact:true }).click()
  await expect(page.getByText(/Your request has been submitted/)).toBeVisible()

  await navigate(page, 'Approvals')
  const request = page.getByRole('row').filter({ hasText:'Demo visitor' })
  await request.getByRole('button', { name:'Preview', exact:true }).click()
  await expect(page.getByRole('region', { name:'Deployment approval preview' })).toContainText('stock_by_warehouse')
  await page.screenshot({ path:'test-results/pages-demo-approval.png' })
  await request.getByRole('button', { name:'Approve & run', exact:true }).click()

  await expect(page).toHaveTitle('History · SQL Deploy')
  const execution = page.getByRole('region', { name:'Deployment execution' })
  await expect(execution).toContainText('Applying migration 004.')
  await expect(execution).toContainText('Done.')
  await expect(page.getByRole('row').filter({ hasText:'Demo visitor' })).toContainText('Succeeded')
  await page.getByRole('tab', { name:'Review & evidence', exact:true }).click()
  await page.getByRole('button', { name:'View SQL scripts' }).click()
  await expect(page.getByLabel('SQL for Testing Up 004')).toContainText('CREATE VIEW')
  await page.screenshot({ path:'test-results/pages-demo-history.png' })

  await navigate(page, 'Fleet')
  const status = page.getByRole('region', { name:'Migration status by connection' })
  await expect(status.getByRole('row', { name:/Testing/ }).getByRole('cell', { name:/Applied/ })).toHaveCount(3)
  await expect(status.getByRole('row', { name:/Testing/ }).getByRole('cell', { name:/Pending/ })).toHaveCount(1)
})

test('fleet reports drift from the seeded snapshot and verifies a Down script', async ({ page }) => {
  await open(page, 'fleet')
  await page.getByRole('tab', { name:'Schema drift', exact:true }).click()
  await page.getByLabel(/Baseline/).selectOption({ index:1 })
  await page.getByRole('button', { name:'Run drift report', exact:true }).click()
  await expect(page.getByRole('region', { name:'Drift by connection' }).getByRole('row', { name:/Production/ })).toContainText('1')
  await page.getByRole('tab', { name:'Verify migration', exact:true }).click()
  await page.getByLabel(/Scratch/).first().selectOption({ label:'Scratch' })
  await page.getByRole('checkbox', { name:/003_add_reorder_point/ }).check()
  await page.getByRole('checkbox').last().check()
  await page.getByRole('button', { name:'Verify Up and Down', exact:true }).click()
  await expect(page.getByRole('region', { name:'Verification result' })).toContainText('The schema is the same as before.')
})

for (const engine of ['PostgreSQL', 'MySQL']) test(`the ${engine} workspace has its own databases`, async ({ page }) => {
  await open(page, 'query')
  await workspace(page).selectOption({ label:`Inventory · ${engine}` })
  await expect(page.getByText('Ready when you are')).toBeVisible()
  await openSavedQuery(page, 'Low stock with its warehouse')
  await page.getByRole('button', { name:/Run query/ }).click()
  await expect(page.getByRole('gridcell', { name:'Staplers', exact:true })).toBeVisible()
})

test('phones can use every page of the demo without sideways scrolling', async ({ page }) => {
  await page.setViewportSize({ width:390, height:844 })
  await page.goto('./')
  await expect(page.getByRole('heading', { level:1 })).toBeVisible()
  await fits(page)
  for (const [hash, title] of [['query', 'Query'], ['fleet', 'Fleet'], ['deploy', 'Deploy'], ['approvals', 'Approvals'], ['history', 'History'], ['schemaCompare', 'Schema Compare'], ['schemaSnapshots', 'Schema Snapshots']]) {
    await open(page, hash)
    await expect(page).toHaveTitle(`${title} · SQL Deploy`)
    await fits(page)
    await expect(page.getByRole('link', { name:'Product website' })).toBeInViewport()
  }
  await page.getByRole('button', { name:'Open navigation' }).click()
  await page.getByRole('dialog', { name:'Navigation' }).getByRole('button', { name:'Query', exact:true }).click()
  await expect(page).toHaveTitle('Query · SQL Deploy')
  await page.screenshot({ path:'test-results/pages-demo-mobile.png' })
})
