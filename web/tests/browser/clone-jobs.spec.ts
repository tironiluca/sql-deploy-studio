import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('clone work is queued with explicit masks, subsets and isolation and retains durable controls',async({page})=>{
  let submitted:any,key='',jobs:any[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname,method=route.request().method()
    if(path==='/api/targets')return route.fulfill({json:[{id:'source',name:'Source',tags:[]},{id:'destination',name:'Disposable',tags:[]}]})
    if(path==='/api/database-clone/preview')return route.fulfill({json:{sourceTargetName:'Source',destinationTargetName:'Disposable',destinationIsEmpty:true,schemaObjects:[],tables:[{schema:'dbo',name:'People',rowCount:2,hasIdentity:false}],totalRowCount:2}})
    if(path==='/api/clone-jobs'){
      if(method==='POST'){submitted=route.request().postDataJSON();key=route.request().headers()['idempotency-key'];jobs=[{id:'job',destinationTargetId:'destination',status:'Queued',phase:'Waiting',tablesCopied:0,rowsCopied:0,expiresAtUtc:submitted.expiresAtUtc,quarantined:true}];return route.fulfill({json:jobs[0]})}
      return route.fulfill({json:jobs})
    }
    if(path==='/api/clone-jobs/job/cancel'){jobs[0]={...jobs[0],status:'Quarantined',phase:'Copy stopped'};return route.fulfill({json:jobs[0]})}
    if(path==='/api/clone-jobs/job/cleanup'){jobs[0]={...jobs[0],status:'CleanupQueued',phase:'Cleanup requested'};return route.fulfill({json:jobs[0]})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#databaseClone');await page.getByLabel('Empty destination').selectOption('destination');await page.getByRole('button',{name:'Preview changes',exact:true}).click()
  const preview=page.getByRole('region',{name:'Clone preview',exact:true}),queue=preview.getByRole('button',{name:'Queue sandbox clone job',exact:true})
  await expect(queue).toBeDisabled();await preview.getByRole('button',{name:'Add row filter',exact:true}).click();await preview.getByLabel('Filter column',{exact:true}).fill('Id');await preview.getByRole('combobox',{name:'Filter 1 type',exact:true}).selectOption('Int');await preview.getByLabel('Filter value',{exact:true}).fill('1')
  await preview.getByRole('button',{name:'Add column mask',exact:true}).click();await preview.getByLabel('Mask column',{exact:true}).fill('Email')
  const isolation=preview.getByLabel('Source row isolation',{exact:true})
  await expect(isolation).toHaveValue('snapshot')
  await isolation.selectOption('readCommitted')
  await expect(preview).toContainText('Tables may reflect different points in time')
  await preview.getByRole('checkbox',{name:/I reviewed sensitive columns/}).check();await queue.click()
  const inbox=page.getByRole('region',{name:'Sandbox jobs',exact:true});await expect(inbox).toContainText('Queued · Quarantined')
  expect(submitted).toMatchObject({sourceTargetId:'source',destinationTargetId:'destination',dataTables:[{schema:'dbo',name:'People'}],filters:[{schema:'dbo',table:'People',column:'Id',operator:'Equal',type:'Int',value:'1'}],masks:[{schema:'dbo',table:'People',column:'Email',kind:'Redact'}],isolatedDisposableDestination:true,useReadCommitted:true});expect(key).toMatch(/^clone-/)
  await inbox.getByRole('button',{name:'Cancel sandbox job',exact:true}).click();await expect(inbox).toContainText('Copy stopped')
  await inbox.getByRole('button',{name:'Clean up sandbox (deletes database)',exact:true}).click();await expect(inbox).toContainText('CleanupQueued')
  await page.reload();await expect(page.getByRole('region',{name:'Sandbox jobs',exact:true})).toContainText('CleanupQueued')
})

test('download a source-only clone with independent schema and row selections', async ({page}) => {
  let submitted: any
  await page.route('**/api/**',route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/targets') return route.fulfill({json:[{id:'source',name:'Inventory',tags:[]}]})
    if (path === '/api/database-clone/preview') return route.fulfill({json:{
      sourceTargetName:'Inventory',destinationTargetName:'',destinationIsEmpty:true,schemaObjects:[],totalRowCount:3,
      tables:['People','Log','Archive'].map(name=>({schema:'dbo',name,rowCount:1,hasIdentity:false})),
    }})
    if (path === '/api/database-clone/script') {
      submitted = route.request().postDataJSON()
      return route.fulfill({contentType:'application/sql',body:'-- clone'})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page)
  await page.goto('/#databaseClone')
  await page.getByRole('button',{name:'Preview changes',exact:true}).click()
  await page.getByLabel('Copy data for dbo.Log', {exact:true}).uncheck()
  await page.getByLabel('Exclude table dbo.Archive', {exact:true}).check()
  await expect(page.getByLabel('Copy data for dbo.Archive', {exact:true})).toBeDisabled()
  await page.getByLabel('Source row isolation', {exact:true}).selectOption('readCommitted')
  const download = page.waitForEvent('download')
  await page.getByRole('button',{name:'Download clone script'}).click()
  expect((await download).suggestedFilename()).toBe('Inventory-clone.sql')
  expect(submitted).toEqual({sourceTargetId:'source',dataTables:[{schema:'dbo',name:'People'}],
    excludedTables:[{schema:'dbo',name:'Archive'}],filters:[],masks:[],useReadCommitted:true})
})

test('native sandbox selects same-engine destinations and clears them when switching engines',async({page})=>{
  await page.route('**/api/**',route=>{
    if (new URL(route.request().url()).pathname === '/api/targets')
      return route.fulfill({json:[
        {id:'pg',name:'Catalog',engine:'postgresql',tags:[]},
        {id:'copy',name:'Isolated',engine:'postgresql',tags:[]},
        {id:'my',name:'Other',engine:'mysql',tags:[]},
        {id:'legacy',name:'Windows',tags:[]},
      ]})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page)
  await page.goto('/#databaseClone')
  const destination = page.getByLabel('Empty destination')
  await expect(destination.locator('option')).toHaveText(['Script download only','Isolated'])
  await destination.selectOption('copy')
  await page.getByRole('combobox',{name:'Source',exact:true}).selectOption('my')
  await expect(destination).toHaveValue('')
  await expect(destination.locator('option')).toHaveText(['Script download only'])
  await expect(page.getByText('MySQL copies ordinary tables',{exact:false})).toBeVisible()
})
