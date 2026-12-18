import { test, expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test('duplicates one or many personal connections and reports failures without removing originals',async({page})=>{
  const targets=[{id:'first',name:'First',revision:'r1',tags:[],connectionStringMasked:'********'}, {id:'second',name:'Second',revision:'r2',tags:[],connectionStringMasked:'********'}]
  let payload:any
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/workspace/session')return route.fulfill({json:{userId:'alice',name:'Alice',workspaceId:'user:alice',isAdministrator:false,workspaces:[
      {id:'user:alice',name:'My workspace',permissions:'All'},{id:'project:team',name:'Team',permissions:'All'},{id:'project:view',name:'View only',permissions:'View'}]}})
    if(path==='/api/targets')return route.fulfill({json:targets})
    if(path.startsWith('/api/account/preferences/'))return route.fulfill({json:{value:null,revision:null}})
    if(path==='/api/workspace/connections/duplicate'){
      payload=route.request().postDataJSON()
      return route.fulfill({json:{results:payload.connections.map((t:any)=>({targetId:t.targetId,copyId:t.targetId==='first'?'copy':null,message:t.targetId==='first'?null:'The connection changed. Refresh it.'}))}})
    }
    return route.fulfill({json:[]})
  })
  await page.goto('/')
  await page.getByLabel('Select all shown connections').check()
  await page.getByRole('combobox',{name:'Share with project',exact:true}).selectOption('project:team')
  await expect(page.getByRole('combobox',{name:'Share with project',exact:true}).getByRole('option',{name:'View only'})).toHaveCount(0)
  await page.getByLabel('Filter by name or tag').fill('First')
  await page.getByRole('button',{name:'Duplicate selected to project',exact:true}).click()
  expect(payload).toEqual({projectId:'team',connections:[{targetId:'first',revision:'r1'},{targetId:'second',revision:'r2'}]})
  await expect(page.getByRole('status')).toContainText('Duplicated 1 of 2 connections to Team')
  await expect(page.getByRole('alert')).toContainText('Second: The connection changed')
  await expect(page.getByLabel('Select First',{exact:true})).not.toBeChecked()
  await page.getByLabel('Filter by name or tag').fill('')
  await expect(page.getByLabel('Select Second',{exact:true})).toBeChecked()
  await expect(page.getByRole('row',{name:/First/})).toBeVisible()
  await expect(page.getByRole('row',{name:/Second/})).toBeVisible()
  await page.getByRole('row',{name:/First/}).getByRole('button',{name:'Duplicate to project',exact:true}).click()
  await page.getByRole('button',{name:'Duplicate selected to project',exact:true}).click()
  expect(payload.connections).toEqual([{targetId:'first',revision:'r1'}])
})

test('edits migration grouping individually and in bulk, preserving fields left unchecked',async({page},testInfo)=>{
  let items=[{file:'0001_first.sql',version:'0001',content:'SELECT 1;',revision:'r1',topic:'Old',releaseVersion:'1.0',step:10,hasDown:false,modifiedAt:'2026-10-16T09:00:00Z'},
    {file:'0002_second.sql',version:'0002',content:'SELECT 2;',revision:'r2',topic:'Old',releaseVersion:'2.0',step:20,hasDown:false,modifiedAt:'2026-10-16T09:00:00Z'}]
  const writes:any[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname,method=route.request().method()
    if(path==='/api/migrations')return route.fulfill({json:items})
    if(path==='/api/migrations/metadata'){
      const body=route.request().postDataJSON();writes.push(body)
      items=items.map(m=>{const edit=body.scripts.find((s:any)=>s.file===m.file);return edit?{...m,...edit.metadata,revision:m.revision+'b'}:m})
      return route.fulfill({json:items})
    }
    const item=items.find(m=>path==='/api/migrations/'+m.file)
    if(item){
      if(method==='PUT'){const body=route.request().postDataJSON();writes.push(body);Object.assign(item,{content:body.content,...body.metadata,revision:'updated'})}
      return route.fulfill({json:item})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#migrations')
  await page.getByRole('row',{name:/0001_first.sql/}).getByRole('button',{name:'Edit',exact:true}).click()
  const editor=page.getByRole('region',{name:'Migration script',exact:true})
  await editor.getByLabel('Topic',{exact:true}).fill('Orders')
  await editor.getByLabel('Version group',{exact:true}).fill('3.0')
  await editor.getByLabel('Step',{exact:true}).fill('2')
  await editor.getByRole('button',{name:'Save changes',exact:true}).click()
  expect(writes[0]).toMatchObject({content:'SELECT 1;',revision:'r1',metadata:{topic:'Orders',releaseVersion:'3.0',step:2}})
  await page.getByLabel('Select all shown migrations').check()
  const bulk=page.getByRole('region',{name:'Bulk migration metadata'})
  await bulk.getByRole('button',{name:'Edit metadata',exact:true}).click()
  await bulk.getByLabel('Set topic',{exact:true}).check()
  await bulk.getByLabel('Bulk topic',{exact:true}).fill('Release')
  await bulk.getByLabel('Set step',{exact:true}).check()
  await bulk.getByLabel('Bulk step',{exact:true}).fill('5')
  await bulk.getByLabel('Assign consecutive steps from this number in current list order').check()
  await page.getByLabel('Filter by file name or version').fill('0001')
  await bulk.getByRole('button',{name:'Save selected metadata'}).click()
  expect(writes[1].scripts).toEqual([
    {file:'0001_first.sql',revision:'updated',metadata:{topic:'Release',releaseVersion:'3.0',step:5}},
    {file:'0002_second.sql',revision:'r2',metadata:{topic:'Release',releaseVersion:'2.0',step:6}},
  ])
  await expect(page.getByRole('status')).toHaveText('Updated metadata for 2 migrations.')
  await expect(bulk.getByRole('button',{name:'Edit metadata',exact:true})).toHaveAttribute('aria-expanded','false')
  await bulk.getByRole('button',{name:'Edit metadata',exact:true}).click()
  await expect(bulk.getByLabel('Set topic',{exact:true})).not.toBeChecked()
  await expect(bulk.getByRole('button',{name:'Save selected metadata'})).toBeDisabled()
  await page.setViewportSize({width:390,height:844})
  expect(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth)).toBe(true)
  await page.screenshot({path:testInfo.outputPath('bulk-metadata-mobile.png'),fullPage:true})
})

test('previews personal scripts, handles stale copies and selects copied versions in project Deploy',async({page},testInfo)=>{
  const personal=[{file:'0008_personal.sql',version:'0008',revision:'personal-r1',topic:'Orders',releaseVersion:'2.0',step:2,hasDown:true,modifiedAt:'2026-10-16T09:00:00Z'}]
  let copied=false,attempt=0
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/migrations')return route.fulfill({json:copied?personal:[]})
    if(path==='/api/migrations/personal')return route.fulfill({json:personal})
    if(path==='/api/migrations/personal/0008_personal.sql')return route.fulfill({json:{...personal[0],content:'-- +migrate Up\nSELECT 8;\n-- +migrate Down\nSELECT 0;'}})
    if(path==='/api/migrations/from-personal'){
      expect(route.request().headers()['x-sqldeploy-workspace']).toBe('project:test-project')
      expect(route.request().postDataJSON()).toEqual({scripts:[{file:'0008_personal.sql',revision:'personal-r1'}]})
      if(attempt++===0)return route.fulfill({status:409,json:{message:'Personal migration changed. Refresh before copying.'}})
      copied=true;return route.fulfill({json:{versions:['0008']}})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#deploy')
  await page.getByRole('button',{name:'Next: Migrations'}).click()
  await page.getByRole('button',{name:'Choose from My workspace'}).click()
  const library=page.getByRole('region',{name:'Personal migration library'})
  await library.getByRole('button',{name:'Preview personal 0008_personal.sql'}).click()
  await expect(library.getByLabel('Personal migration SQL')).toContainText('SELECT 8;')
  await library.getByLabel('Select all shown personal scripts').check()
  await library.getByRole('button',{name:'Copy 1 to project'}).click()
  await expect(library.getByRole('alert')).toContainText('changed')
  await expect(library.getByLabel('Select all shown personal scripts')).toBeChecked()
  await library.getByRole('button',{name:'Copy 1 to project'}).click()
  await expect(page.locator('.migration-picker > .connection-list').getByRole('checkbox',{name:/0008_personal.sql/})).toBeChecked()
  await expect(library.getByRole('status')).toContainText('Copied 1 script')
  await page.screenshot({path:testInfo.outputPath('personal-script-import.png'),fullPage:true})
})
