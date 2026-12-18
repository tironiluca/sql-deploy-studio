import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

async function setup(page:Page) {
  let targets = [{ id:'dev', name:'Development', tags:['DEV'], connectionStringMasked:'********' }]
  const writes:{method:string, body:any}[] = []
  await page.route('**/api/targets**', async route => {
    const request = route.request()
    const method = request.method()
    if(method === 'GET') return route.fulfill({ json:targets })
    if(method === 'POST') {
      const body = request.postDataJSON()
      writes.push({ method, body })
      const target = { id:'qa', name:body.name, tags:body.tags, connectionStringMasked:'********' }
      targets.push(target)
      return route.fulfill({ json:target })
    }
    if(method === 'PUT') {
      const body = request.postDataJSON()
      writes.push({ method, body })
      const target = { id:'dev', name:body.name, tags:body.tags, connectionStringMasked:'********' }
      targets = targets.map(t => t.id === 'dev' ? target : t)
      return route.fulfill({ json:target })
    }
    if(method === 'DELETE') {
      writes.push({ method, body:null })
      targets = targets.filter(t => !request.url().endsWith('/' + t.id))
      return route.fulfill({ status:204 })
    }
    return route.fulfill({ status:405 })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await expect(page.getByRole('row', { name:/Development/ })).toBeVisible()
  return writes
}

test('connections can be created, filtered, edited with or without a replacement secret, and deleted', async ({ page }) => {
  const writes = await setup(page)
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await page.getByRole('button', { name:'Add connection', exact:true }).click()
  await expect(page.getByRole('dialog', { name:'Add connection' })).toBeVisible()
  await expect(page.getByLabel('Name', { exact:true })).toBeFocused()
  await expect(page.getByRole('button', { name:'Add', exact:true })).toBeDisabled()
  await page.getByLabel('Name', { exact:true }).fill('Quality Assurance')
  await page.getByRole('button', { name:'Use a connection string' }).click()
  await page.getByLabel('Connection string', { exact:true }).fill('Server=qa;Password=secret')
  await expect(page.getByLabel('Connection string', { exact:true })).toHaveAttribute('type', 'password')
  await page.getByLabel('Tags (comma separated)').fill(' QA, TEST ')
  await page.getByRole('button', { name:'Add', exact:true }).click()
  await expect(page.getByRole('status')).toHaveText('Connection added.')
  expect(writes[0]).toEqual({ method:'POST', body:{ engine:'sqlserver', name:'Quality Assurance', tags:['QA', 'TEST'], connectionString:'Server=qa;Password=secret',folder:'',environment:'',description:'',allowBackgroundUse:false } })
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(page.getByRole('button', { name:'Add connection', exact:true })).toBeFocused()
  await page.getByRole('button', { name:'Add connection', exact:true }).click()
  await page.getByRole('button', { name:'Use a connection string' }).click()
  await expect(page.getByLabel('Connection string', { exact:true })).toHaveValue('')
  await expect(page.getByLabel('Name', { exact:true })).toHaveValue('')
  await page.getByRole('button', { name:'Cancel', exact:true }).click()

  await page.getByLabel('Filter by name or tag').fill('quality')
  await expect(page.getByRole('row', { name:/Quality Assurance/ })).toBeVisible()
  await expect(page.getByRole('row', { name:/Development/ })).toHaveCount(0)
  await page.getByLabel('Filter by name or tag').fill('dev')
  const row = page.getByRole('row', { name:/Development/ })
  await row.getByRole('button', { name:'Edit', exact:true }).click()
  await expect(page.getByLabel('Connection string', { exact:true })).toHaveValue('')
  await page.getByLabel('Name', { exact:true }).fill('Renamed development')
  await page.getByLabel('Tags (comma separated)').fill('')
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection updated.')
  expect(writes[1]).toEqual({ method:'PUT', body:{ name:'Renamed development', tags:[],folder:'',environment:'',description:'' } })

  const renamed = page.getByRole('row', { name:/Renamed development/ })
  await renamed.getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByLabel('Connection string', { exact:true }).fill('Server=new;Password=replaced')
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  expect(writes[2].body.connectionString).toBe('Server=new;Password=replaced')

  await renamed.getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByLabel('Name', { exact:true }).fill('Unsaved name')
  await page.getByRole('button', { name:'Cancel edit' }).click()
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(renamed).toBeVisible()
  expect(writes).toHaveLength(3)
  await renamed.getByRole('button', { name:'Delete', exact:true }).click()
  await renamed.getByRole('button', { name:'Cancel delete' }).click()
  expect(writes).toHaveLength(3)
  await renamed.getByRole('button', { name:'Delete', exact:true }).click()
  await renamed.getByRole('button', { name:'Confirm delete' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection deleted.')
  await expect(renamed).toHaveCount(0)
  expect(writes[3].method).toBe('DELETE')
  await page.getByLabel('Filter by name or tag').fill('')
  await expect(page.getByRole('row', { name:/Quality Assurance/ })).toBeVisible()
})

test('editing a connection shows its background grant and sends it only when it changes', async ({ page }) => {
  let target:any = { id:'dev', name:'Development', tags:[], connectionStringMasked:'********', revision:'r1', allowBackgroundUse:false }
  const puts:any[] = []
  await page.route('**/api/targets**', async route => {
    const request = route.request()
    if(request.method() === 'GET') return route.fulfill({ json:[target] })
    if(request.method() === 'PUT') {
      const body = request.postDataJSON()
      puts.push(body)
      target = { ...target, name:body.name, revision:'r' + (puts.length + 1), allowBackgroundUse:body.allowBackgroundUse ?? target.allowBackgroundUse }
      return route.fulfill({ json:target })
    }
    return route.fulfill({ status:405 })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  const grant = page.getByLabel('Allow this credential for background deployments and schedules')
  const row = page.getByRole('row', { name:/Development/ })

  await row.getByRole('button', { name:'Edit', exact:true }).click()
  await expect(grant).not.toBeChecked()
  await page.getByLabel('Name', { exact:true }).fill('Renamed')
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection updated.')
  expect(puts[0].allowBackgroundUse).toBeUndefined()

  await page.getByRole('row', { name:/Renamed/ }).getByRole('button', { name:'Edit', exact:true }).click()
  await grant.check()
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection updated.')
  expect(puts[1].allowBackgroundUse).toBe(true)

  await page.getByRole('row', { name:/Renamed/ }).getByRole('button', { name:'Edit', exact:true }).click()
  await expect(grant).toBeChecked()
  await page.getByLabel('Name', { exact:true }).fill('Renamed again')
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection updated.')
  expect(puts[2].allowBackgroundUse).toBeUndefined()

  await page.getByRole('row', { name:/Renamed again/ }).getByRole('button', { name:'Edit', exact:true }).click()
  await grant.uncheck()
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('status')).toHaveText('Connection updated.')
  expect(puts[3].allowBackgroundUse).toBe(false)
})

test('failed edits and deletes retain the connection and display the API error', async ({ page }) => {
  await setup(page)
  await page.route('**/api/targets/dev', route => route.fulfill({ status:409, json:{ message:'Connection is in use.' } }))
  const row = page.getByRole('row', { name:/Development/ })
  await row.getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByLabel('Name', { exact:true }).fill('New name')
  await page.getByRole('button', { name:'Save changes' }).click()
  await expect(page.getByRole('alert')).toHaveText('Connection is in use.')
  await expect(page.getByLabel('Name', { exact:true })).toHaveValue('New name')
  await expect(row).toBeVisible()
  await page.getByRole('button', { name:'Cancel edit' }).click()
  await row.getByRole('button', { name:'Delete', exact:true }).click()
  await row.getByRole('button', { name:'Confirm delete' }).click()
  await expect(page.getByRole('alert')).toHaveText('Connection is in use.')
  await expect(row).toBeVisible()
})

test('failed listing and creation display errors without reporting success', async ({ page }) => {
  await page.route('**/api/targets', route => route.fulfill({ status:403, json:{ message:'Access denied.' } }))
  await mockWorkspaceApi(page); await page.goto('/')
  await expect(page.getByRole('alert')).toHaveText('Access denied.')
  await page.getByRole('button', { name:'Add connection', exact:true }).click()
  await page.getByLabel('Name', { exact:true }).fill('QA')
  await page.getByRole('button', { name:'Use a connection string' }).click()
  await page.getByLabel('Connection string', { exact:true }).fill('Server=qa')
  await page.getByRole('button', { name:'Add', exact:true }).click()
  await expect(page.getByRole('alert')).toHaveText('Access denied.')
  await expect(page.getByRole('status')).toHaveCount(0)
  await expect(page.getByLabel('Connection string', { exact:true })).toHaveValue('Server=qa')
})

test('the connection form is a dialog that Escape or Cancel closes without saving', async ({ page }) => {
  const writes = await setup(page)
  const dialog = page.getByRole('dialog', { name:'Add connection' })
  await page.getByRole('button', { name:'Add connection', exact:true }).click()
  await page.getByLabel('Name', { exact:true }).fill('Draft')
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
  await expect(page.getByRole('button', { name:'Add connection', exact:true })).toBeFocused()

  // A closed form keeps no draft.
  await page.getByRole('button', { name:'Add connection', exact:true }).click()
  await expect(page.getByLabel('Name', { exact:true })).toHaveValue('')
  await page.getByRole('button', { name:'Cancel', exact:true }).click()
  await expect(dialog).toHaveCount(0)

  // The same dialog edits a connection, then returns focus to the row's Edit button.
  const edit = page.getByRole('row', { name:/Development/ }).getByRole('button', { name:'Edit', exact:true })
  await edit.click()
  await expect(page.getByRole('dialog', { name:'Edit connection' })).toBeVisible()
  await expect(page.getByLabel('Name', { exact:true })).toHaveValue('Development')
  await page.keyboard.press('Escape')
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await expect(edit).toBeFocused()
  expect(writes).toHaveLength(0)
})

test('the connection dialog stays inside a short, narrow screen', async ({ page }) => {
  await page.setViewportSize({ width:390, height:500 })
  await setup(page)
  await page.getByRole('button', { name:'Add connection', exact:true }).click()
  const dialog = page.getByRole('dialog', { name:'Add connection' })
  const box = (await dialog.boundingBox())!
  expect(box.x).toBeGreaterThanOrEqual(0)
  expect(box.y).toBeGreaterThanOrEqual(0)
  expect(box.x + box.width).toBeLessThanOrEqual(390)
  expect(box.y + box.height).toBeLessThanOrEqual(500)
  await expect(page.getByRole('button', { name:'Add', exact:true })).toBeInViewport()
})

test('project connections can apply a gradient to selected personal headers', async ({ page }) => {
  const current = [
    { id:'c', name:'Charlie', environment:'Production' },
    { id:'d', name:'Development', environment:'Development' },
    { id:'b', name:'Bravo', environment:'Production' },
    { id:'a', name:'Alpha', environment:'Production' },
  ].map(target => ({
    ...target, tags:[], connectionStringMasked:'********', revision:`revision-${target.id}`,
    connectionContext:{ entryId:`profile-${target.id}`, headerColor:'#336699' },
    editableConnectionContext:{ entryId:`profile-${target.id}`, headerColor:'#336699' },
  }))
  const writes:any[] = []
  await page.route('**/api/targets', route => route.fulfill({ json:current }))
  await page.route('**/api/targets/header-colors', route => {
    const changes = route.request().postDataJSON() as { targetId:string, headerColor:string }[]
    writes.push(changes)
    return route.fulfill({ json:changes.map(change => {
      const target = current.find(item => item.id === change.targetId)!
      target.connectionContext.headerColor = target.editableConnectionContext.headerColor = change.headerColor
      return target
    }) })
  })
  await mockWorkspaceApi(page)
  await page.goto('/')
  await expect(page.getByRole('row', { name:/Alpha/ })).toBeVisible()
  await page.getByLabel('Filter by name or tag').fill('production')
  await page.getByLabel('Select all shown connections').check()
  await expect(page.getByRole('button', { name:'Share selected', exact:true })).toHaveCount(0)
  await page.getByRole('button', { name:'Header color palette' }).click()
  const palette = page.getByRole('form', { name:'Header color palette' })
  await palette.getByLabel('From color').fill('#ffcc00')
  await palette.getByLabel('To color').fill('#cc0000')
  const swatches = palette.getByRole('listitem')
  await expect(swatches).toHaveText(['Alpha', 'Bravo', 'Charlie'])
  await expect(swatches.nth(1)).toHaveCSS('background-color', 'rgb(230, 102, 0)')
  await palette.getByRole('button', { name:'Apply palette' }).click()
  await expect(page.getByRole('status')).toHaveText('Applied the header color palette to 3 connections.')
  expect(writes[0]).toEqual([
    { targetId:'a', revision:'revision-a', entryId:'profile-a', headerColor:'#ffcc00' },
    { targetId:'b', revision:'revision-b', entryId:'profile-b', headerColor:'#e66600' },
    { targetId:'c', revision:'revision-c', entryId:'profile-c', headerColor:'#cc0000' },
  ])
  await expect(page.getByRole('row', { name:/Bravo/ }).locator('.connection-context')).toHaveCSS('background-color', 'rgb(230, 102, 0)')
  await page.getByRole('button', { name:'Clear selection' }).click()
  await page.getByLabel('Filter by name or tag').clear()
  await expect(page.getByRole('row', { name:/Development/ }).locator('.connection-context')).toHaveCSS('background-color', 'rgb(51, 102, 153)')
  await page.getByLabel('Select Development').check()
  await page.getByRole('button', { name:'Header color palette' }).click()
  await expect(palette.getByLabel('To color')).toBeDisabled()
  await palette.getByRole('button', { name:'Apply palette' }).click()
  await expect(page.getByRole('status')).toHaveText('Applied the header color palette to 1 connection.')
  expect(writes[1]).toEqual([{ targetId:'d', revision:'revision-d', entryId:'profile-d', headerColor:'#ffcc00' }])
})

test('private connections are shared with a project in bulk and the ones that stay are reported', async ({ page }) => {
  let current = [
    { id:'a', name:'Alpha', tags:[], connectionStringMasked:'********', revision:'r1' },
    { id:'b', name:'Bravo', tags:[], connectionStringMasked:'********', revision:'r2' },
    { id:'c', name:'Charlie', tags:[], connectionStringMasked:'********', revision:'r3' },
  ]
  const shares:any[] = []
  await page.route('**/api/targets**', route => route.fulfill({ json:current }))
  await mockWorkspaceApi(page)
  await page.route('**/api/workspace/session', route => route.fulfill({ json:{
    userId:'u1', name:'Tester', workspaceId:'user:u1', isAdministrator:false,
    workspaces:[
      { id:'user:u1', name:'My workspace', permissions:'All' },
      { id:'project:team', name:'Team', permissions:'All' },
      { id:'project:readers', name:'Readers', permissions:'View, Query' },
    ],
  } }))
  await page.route('**/api/workspace/connections/share', route => {
    const body = route.request().postDataJSON()
    shares.push(body)
    const results = body.connections.map((c:any) => c.targetId === 'c'
      ? { targetId:'c', shared:false, message:'Finish outstanding deployments and remove Git Sync tasks before sharing this connection.' }
      : { targetId:c.targetId, shared:true, message:null })
    current = current.filter(t => !results.some((r:any) => r.targetId === t.id && r.shared))
    return route.fulfill({ json:{ workspaceId:'project:team', results } })
  })
  await page.goto('/')
  await expect(page.getByRole('row', { name:/Alpha/ })).toBeVisible()
  const toolbar = page.getByRole('group', { name:'Share selected connections' })
  await expect(toolbar).toHaveCount(0)

  await page.getByLabel('Select Alpha').check()
  await page.getByLabel('Select Charlie').check()
  await expect(toolbar).toContainText('2 selected')
  // Only projects where this person manages connections are offered.
  await expect(toolbar.getByLabel('Share with project').locator('option')).toHaveText(['Choose a project', 'Team'])
  await expect(toolbar.getByRole('button', { name:'Share selected' })).toBeDisabled()
  await toolbar.getByLabel('Share with project').selectOption('project:team')
  await toolbar.getByRole('button', { name:'Share selected' }).click()
  await expect(toolbar).toContainText('Move 2 connections into “Team”?')
  await toolbar.getByRole('button', { name:'Cancel share' }).click()
  expect(shares).toHaveLength(0)

  await toolbar.getByRole('button', { name:'Share selected' }).click()
  await toolbar.getByRole('button', { name:'Confirm share' }).click()
  await expect(page.getByRole('status')).toHaveText('Shared 1 of 2 connections with Team. The others stayed in your workspace.')
  expect(shares).toEqual([{ projectId:'team', connections:[{ targetId:'a', revision:'r1' }, { targetId:'c', revision:'r3' }] }])
  await expect(page.getByRole('alert')).toContainText('Charlie')
  await expect(page.getByRole('alert')).toContainText('remove Git Sync tasks')
  await expect(page.getByRole('row', { name:/Alpha/ })).toHaveCount(0)
  await expect(page.getByRole('row', { name:/Charlie/ })).toBeVisible()
  // What did not move stays selected so it can be retried; the filter does not silently drop it.
  await expect(page.getByLabel('Select Charlie')).toBeChecked()
  await page.getByLabel('Filter by name or tag').fill('bravo')
  await page.getByLabel('Select all shown connections').check()
  await expect(toolbar).toContainText('2 selected (1 hidden by the filter)')
  await toolbar.getByRole('button', { name:'Clear selection' }).click()
  await expect(toolbar).toHaveCount(0)
  await expect(page.getByLabel('Select Bravo')).not.toBeChecked()
})
