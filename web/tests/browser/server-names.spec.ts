import { test, expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const context = (id:string, server:string, serverAlias?:string) => ({ entryId:`entry-${id}`, profileName:'Personal', server, database:id, serverAlias })
const connection = (id:string, name:string, server:string, serverAlias?:string) =>
  ({ id, name, tags:[], connectionStringMasked:'********', revision:'r1', connectionContext:context(id, server, serverAlias) })

test('a friendly server name heads its group, is shared by the server\'s other connections, and is saved only when changed', async ({ page }) => {
  await mockWorkspaceApi(page)
  let targets:any[] = [
    connection('one', 'Database One', 'host\\prod', 'Production SQL'),
    connection('two', 'Database Two', 'host\\prod'),
    connection('three', 'Database Three', 'other'),
  ]
  const puts:any[] = []
  await page.route('**/api/targets**', async route => {
    const request = route.request()
    if (request.method() === 'GET') return route.fulfill({ json:targets })
    const body = request.postDataJSON()
    const id = request.url().split('/').pop()
    puts.push({ id, body })
    targets = targets.map(t => t.id === id ? { ...t, name:body.name, revision:'r2', connectionContext:{ ...t.connectionContext, serverAlias:body.serverAlias ?? t.connectionContext.serverAlias } } : t)
    return route.fulfill({ json:targets.find(t => t.id === id) })
  })
  await page.route('**/api/explorer/**', route => route.fulfill({ json:{ tables:[], views:[], routines:[] } }))
  await page.goto('/')
  await page.getByLabel('Group by server', { exact:true }).check()
  await expect(page.getByRole('button', { name:'▾ Production SQL (2)', exact:true })).toBeVisible()
  await expect(page.getByRole('button', { name:'▾ other (1)', exact:true })).toBeVisible()
  await expect(page.getByRole('button', { name:'▾ host\\prod (2)', exact:true })).toHaveCount(0)

  const edit = (name:string) => page.getByRole('row', { name:new RegExp(name) }).getByRole('button', { name:'Edit', exact:true }).click()
  await edit('Database Three')
  await expect(page.getByLabel('Server name')).toHaveValue('')
  await page.getByLabel('Server name').fill('  Reporting SQL ')
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection updated.')
  expect(puts[0]).toMatchObject({ id:'three', body:{ serverAlias:'Reporting SQL' } })
  await expect(page.getByRole('button', { name:'▾ Reporting SQL (1)', exact:true })).toBeVisible()

  // Opening and saving a connection that already has a name leaves the name out of the request.
  await edit('Database One')
  await expect(page.getByLabel('Server name')).toHaveValue('Production SQL')
  await page.getByLabel('Name', { exact:true }).fill('Database 1')
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection updated.')
  expect(puts[1].body).not.toHaveProperty('serverAlias')

  await page.getByRole('button', { name:'Query', exact:true }).click()
  await expect(page.locator('.connection-server-group > summary').filter({ hasText:'Production SQL' })).toContainText('(2)')
  await page.getByLabel('Search query connections').fill('production')
  await expect(page.getByRole('checkbox', { name:/Database 1/ })).toBeVisible()
  await expect(page.getByRole('checkbox', { name:/Database Two/ })).toBeVisible()
  await expect(page.getByRole('checkbox', { name:/Database Three/ })).toHaveCount(0)
})
