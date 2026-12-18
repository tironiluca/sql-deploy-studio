import { test, expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test('server grouping and entry colors survive reload and keep individual selection',async({page})=>{
  await mockWorkspaceApi(page)
  let targets=[
    {id:'one',name:'Database One',tags:[],connectionStringMasked:'********',connectionContext:{entryId:'entry-one',profileName:'Personal One',server:'host',database:'one',headerColor:'#FFFFFF'}},
    {id:'two',name:'Database Two',tags:[],connectionStringMasked:'********',connectionContext:{entryId:'entry-two',profileName:'Personal Two',server:'host',database:'two',headerColor:'#000000'}},
    {id:'instance',name:'Instance',tags:[],connectionStringMasked:'********',connectionContext:{entryId:'entry-three',profileName:'Other',server:'host\\other',database:'one',headerColor:'#336699'}},
  ]
  await page.route('**/api/targets',route=>route.fulfill({json:targets}))
  await page.route('**/api/explorer/**',route=>route.fulfill({json:{tables:[],views:[],routines:[]}}))
  await page.route('**/api/queries',route=>route.fulfill({json:targets.slice(0,2).map(t=>({targetId:t.id,targetName:t.name,connectionContext:t.connectionContext,error:'Example failure'}))}))
  await page.goto('/')
  await page.getByLabel('Group by server',{exact:true}).check()
  await expect(page.getByRole('button',{name:'▾ host (2)',exact:true})).toBeVisible()
  await page.getByRole('button',{name:'▾ host (2)',exact:true}).click()
  await expect(page.getByRole('row').filter({hasText:'Database One'})).toHaveCount(0)
  await page.reload()
  await expect(page.getByLabel('Group by server',{exact:true})).toBeChecked()
  await expect(page.getByRole('button',{name:'▾ host (2)',exact:true})).toBeVisible()
  await page.getByRole('button',{name:'Query',exact:true}).click()
  await expect(page.getByLabel('Group by server',{exact:true})).toBeChecked()
  await expect(page.locator('.connection-server-group > summary').filter({hasText:/^host \(2\)$/})).toBeVisible()
  await page.getByRole('checkbox',{name:/Database Two/}).check()
  await page.getByRole('textbox',{name:'SQL query editor'}).focus()
  await page.keyboard.press('Control+a');await page.keyboard.insertText('SELECT 1')
  await page.getByRole('button',{name:/Run query/}).click()
  await expect(page.getByRole('log',{name:'Query execution messages'})).toContainText('Example failure')
  await page.getByRole('button',{name:'Results (2)',exact:true}).click()
  const first=page.getByRole('tab',{name:/Database One/})
  const second=page.getByRole('tab',{name:/Database Two/})
  await expect(first).toHaveCSS('background-color','rgb(255, 255, 255)')
  await expect(first).toHaveCSS('color','rgb(0, 0, 0)')
  await second.click()
  await expect(second).toHaveCSS('background-color','rgb(0, 0, 0)')
  await expect(second).toHaveCSS('color','rgb(255, 255, 255)')
  await expect(second).toContainText('Personal Two')
  await expect(page.getByRole('tabpanel', { name:/Database Two · Personal Two · host \/ two/ })).toContainText('Example failure')
})
