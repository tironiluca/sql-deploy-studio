import { test, expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test('workspace switching resets private selections and sends the selected scope on requests',async({page})=>{
  let workspace='user:alice'
  const received:string[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    const scope=route.request().headers()['x-sqldeploy-workspace'] ?? 'user:alice'
    if(path==='/api/workspace/session'){
      workspace=scope
      return route.fulfill({json:{userId:'alice',name:'Alice',workspaceId:scope,isAdministrator:false,workspaces:[{id:'user:alice',name:'My workspace',permissions:'All'},{id:'project:team',name:'Team',permissions:'All'}]}})
    }
    if(path==='/api/targets'){
      received.push(scope)
      return route.fulfill({json:[{id:scope,name:scope==='user:alice'?'Private database':'Team database',tags:[],connectionStringMasked:'********',revision:'v1'}]})
    }
    if(path.startsWith('/api/account/preferences/'))return route.fulfill({json:{value:null,revision:null}})
    return route.fulfill({json:[]})
  })
  await page.goto('/')
  await expect(page.getByRole('row',{name:/Private database/})).toBeVisible()
  await page.getByRole('button',{name:'Add connection',exact:true}).click()
  await page.getByLabel('Name',{exact:true}).fill('Unsaved private name')
  await page.getByLabel('Active workspace',{exact:true}).selectOption('project:team')
  await expect(page.getByRole('row',{name:/Team database/})).toBeVisible()
  await expect(page.getByRole('row',{name:/Private database/})).toHaveCount(0)
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await page.getByRole('button',{name:'Add connection',exact:true}).click()
  await expect(page.getByLabel('Name',{exact:true})).toHaveValue('')
  expect(workspace).toBe('project:team')
  expect(received).toEqual(['user:alice','project:team'])
})

test('new credentials require an explicit background-use choice and secrets clear after saving',async({page})=>{
  let posted:any
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/workspace/session')return route.fulfill({json:{userId:'alice',name:'Alice',workspaceId:'user:alice',isAdministrator:false,workspaces:[{id:'user:alice',name:'My workspace',permissions:'All'}]}})
    if(path.startsWith('/api/account/preferences/'))return route.fulfill({json:{value:null,revision:null}})
    if(path==='/api/targets'&&route.request().method()==='POST'){
      posted=route.request().postDataJSON()
      return route.fulfill({json:{id:'private',name:posted.name,tags:[],connectionStringMasked:'********',revision:'v1'}})
    }
    return route.fulfill({json:[]})
  })
  await page.goto('/')
  await page.getByRole('button',{name:'Add connection',exact:true}).click()
  const grant=page.getByLabel('Allow this credential for background deployments and schedules')
  await expect(grant).not.toBeChecked()
  await page.getByLabel('Name',{exact:true}).fill('Private')
  await page.getByRole('button',{name:'Use a connection string'}).click()
  await page.getByLabel('Connection string',{exact:true}).fill('Server=test;Password=private-secret')
  await grant.check()
  await page.getByRole('button',{name:'Add',exact:true}).click()
  expect(posted.allowBackgroundUse).toBe(true)
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await page.getByRole('button',{name:'Add connection',exact:true}).click()
  await page.getByRole('button',{name:'Use a connection string'}).click()
  await expect(page.getByLabel('Connection string',{exact:true})).toHaveValue('')
  await expect(page.getByRole('main')).not.toContainText('private-secret')
})

test('account favorites survive a browser reload',async({page})=>{
  await page.route('**/api/**',route=>route.fulfill({json:new URL(route.request().url()).pathname==='/api/targets'
    ? [{id:'one',name:'First',tags:[],connectionStringMasked:'********'},{id:'two',name:'Second',tags:[],connectionStringMasked:'********'}] : []}))
  await mockWorkspaceApi(page)
  await page.goto('/')
  const saved=page.waitForResponse(response=>response.url().endsWith('/api/account/preferences/connection-favorites') && response.request().method()==='PUT')
  await page.getByRole('button',{name:'Favorite First',exact:true}).click()
  await saved
  await page.reload()
  await expect(page.getByRole('button',{name:'Favorite First',exact:true})).toHaveAttribute('aria-pressed','true')
  await page.getByLabel('Show my favorites only').check()
  await expect(page.getByRole('button',{name:'Favorite Second',exact:true})).toHaveCount(0)
})

test('appearance reports a conflicting account save',async({page})=>{
  await page.route('**/api/**',route=>route.fulfill({json:[]}))
  await mockWorkspaceApi(page)
  await page.route('**/api/account/preferences/appearance',route=>route.request().method()==='PUT'
    ? route.fulfill({status:409,json:{message:'Appearance changed in another session. Reload before saving.'}})
    : route.fulfill({json:{value:null,revision:null}}))
  await page.goto('/#settings')
  await page.getByRole('tab',{name:'Appearance',exact:true}).click()
  const input=page.locator('input[title="Page background"]')
  await expect(input).toBeEnabled()
  await input.fill('#112233')
  await expect(page.getByRole('alert')).toContainText('Appearance changed in another session')
})

test('A configured operator can import before destroying Legacy workspace and see retirement after reload',async({page})=>{
  let imported=false, destroyed=false
  const actions:string[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/workspace/session')return route.fulfill({json:{
      userId:'migration-user',name:'EXAMPLE\\migration-operator',workspaceId:'user:migration-user',isAdministrator:false,
      canMigrateLegacy:true,legacyImported:imported,legacyDestroyed:destroyed,
      workspaces:[{id:'user:migration-user',name:'My workspace',permissions:'All'}],
    }})
    if(path.startsWith('/api/account/preferences/'))return route.fulfill({json:{value:null,revision:null}})
    if(path==='/api/workspace/legacy/import'){
      expect(route.request().method()).toBe('POST');actions.push('import');imported=true
      return route.fulfill({status:204})
    }
    if(path==='/api/workspace/legacy'){
      expect(route.request().method()).toBe('DELETE');expect(imported).toBe(true);actions.push('destroy');destroyed=true
      return route.fulfill({status:204})
    }
    return route.fulfill({json:[]})
  })
  await page.goto('/#settings')
  await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  await expect(page.getByRole('button',{name:'Destroy Legacy workspace',exact:true})).toBeDisabled()
  await page.getByRole('button',{name:'Import Legacy workspace',exact:true}).click()
  await expect(page.getByRole('status')).toContainText('Import complete')
  await expect(page.getByRole('button',{name:'Import Legacy workspace',exact:true})).toBeDisabled()
  await page.getByRole('button',{name:'Destroy Legacy workspace',exact:true}).click()
  await expect(page.getByRole('status')).toContainText('Legacy workspace was removed')
  expect(actions).toEqual(['import','destroy'])
  await page.reload()
  await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  await expect(page.getByRole('status')).toContainText('Legacy workspace was removed')
  await expect(page.getByRole('button',{name:'Destroy Legacy workspace',exact:true})).toHaveCount(0)
})

test('other accounts cannot see Legacy migration actions',async({page})=>{
  await page.route('**/api/**',route=>route.fulfill({json:[]}))
  await mockWorkspaceApi(page)
  await page.goto('/#settings')
  await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  await expect(page.getByRole('button',{name:'Import Legacy workspace',exact:true})).toHaveCount(0)
  await expect(page.getByRole('button',{name:'Destroy Legacy workspace',exact:true})).toHaveCount(0)
})
