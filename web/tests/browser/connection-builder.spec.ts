import { test,expect,type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

async function setup(page:Page){
  const writes:any[]=[]
  let target:any=null
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets' && route.request().method()==='POST'){
      const body=route.request().postDataJSON();writes.push(body)
      target={id:'one',name:body.name,tags:[],revision:'v1',connectionStringMasked:'********'}
      return route.fulfill({json:target})
    }
    if(path==='/api/targets')return route.fulfill({json:target ? [target]:[]})
    if(path==='/api/workspace/profiles/one' && route.request().method()==='PUT'){
      writes.push(route.request().postDataJSON());return route.fulfill({json:{id:'profile',revision:'v2'}})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page)
  await page.goto('/')
  await page.getByRole('button',{name:'Add connection',exact:true}).click()
  await page.getByLabel('Name',{exact:true}).fill('Built connection')
  return writes
}

test('connection details build an escaped secret and clear after saving on a phone',async({page},testInfo)=>{
  await page.setViewportSize({width:390,height:844})
  const writes=await setup(page)
  await page.getByRole('button',{name:'Build from connection details',exact:true}).click()
  await page.getByLabel('Server',{exact:true}).fill('sql.example,1433')
  await page.getByLabel('Database',{exact:true}).fill('App')
  await page.getByLabel('SQL login',{exact:true}).fill('deployer')
  await page.getByLabel('Password',{exact:true}).fill('demo;only"quoted')
  await expect(page.getByLabel('Encrypt SQL connection')).toBeChecked()
  await expect(page.getByLabel('Trust server certificate without validation')).not.toBeChecked()
  expect(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth)).toBe(true)
  await page.screenshot({path:testInfo.outputPath('connection-builder-mobile.png'),fullPage:true})
  await page.getByRole('button',{name:'Use connection details',exact:true}).click()
  await expect(page.getByRole('group',{name:'New connection details'})).toHaveCount(0)
  await page.getByRole('button',{name:'Add',exact:true}).click()
  await expect(page.getByRole('status')).toHaveText('Connection added.')
  expect(writes[0].connectionString).toBe('Server="sql.example,1433";Database="App";User ID="deployer";Password="demo;only""quoted";Encrypt=True;TrustServerCertificate=False;Connect Timeout=15;')
  expect(writes[0].allowBackgroundUse).toBe(false)
  await expect(page.getByRole('dialog')).toHaveCount(0)
  await page.getByRole('button',{name:'Add connection',exact:true}).click()
  await expect(page.getByLabel('Connection string',{exact:true})).toHaveValue('')
  await page.getByRole('button',{name:'Build from connection details',exact:true}).click()
  await expect(page.getByLabel('Password',{exact:true})).toHaveValue('')
})

test('Windows service authentication discards the entered SQL credentials',async({page})=>{
  const writes=await setup(page)
  await page.getByRole('button',{name:'Build from connection details',exact:true}).click()
  await page.getByLabel('Server',{exact:true}).fill('server\\instance')
  await page.getByLabel('Database',{exact:true}).fill('App')
  await page.getByLabel('SQL login',{exact:true}).fill('discarded-user')
  await page.getByLabel('Password',{exact:true}).fill('discarded-secret')
  await page.getByLabel('Authentication mode').selectOption('windows')
  await expect(page.getByRole('group',{name:'New connection details',exact:true})).toContainText("application's Windows service identity")
  await page.getByRole('button',{name:'Use connection details',exact:true}).click()
  await page.getByRole('button',{name:'Add',exact:true}).click()
  await expect(page.getByRole('status')).toHaveText('Connection added.')
  expect(writes[0].connectionString).toContain('Integrated Security=True;')
  expect(writes[0].connectionString).not.toContain('discarded')
})

test('opening or cancelling the builder preserves a pasted string and missing details make no request',async({page})=>{
  const writes=await setup(page)
  await page.getByLabel('Connection string',{exact:true}).fill('Server=existing;Database=App;ApplicationIntent=ReadOnly')
  const toggle=page.getByRole('button',{name:'Build from connection details',exact:true})
  await toggle.click()
  await page.getByRole('button',{name:'Use connection details',exact:true}).click()
  await expect(page.getByRole('alert')).toContainText('Enter a server and database.')
  expect(writes).toHaveLength(0)
  await toggle.click()
  await expect(page.getByLabel('Connection string',{exact:true})).toHaveValue('Server=existing;Database=App;ApplicationIntent=ReadOnly')
})

test('credential profiles also support the connection builder',async({page})=>{
  const writes=await setup(page)
  await page.getByLabel('Connection string',{exact:true}).fill('Server=initial;Database=App')
  await page.getByRole('button',{name:'Add',exact:true}).click()
  await page.getByRole('button',{name:'Credentials and sharing',exact:true}).click()
  const profiles=page.locator('.connection-profiles')
  await profiles.getByRole('button',{name:'Build from connection details',exact:true}).click()
  await profiles.getByLabel('Server',{exact:true}).fill('readonly-server')
  await profiles.getByLabel('Database',{exact:true}).fill('App')
  await profiles.getByLabel('SQL login',{exact:true}).fill('reader')
  await profiles.getByLabel('Password',{exact:true}).fill('private-secret')
  await profiles.getByRole('button',{name:'Use connection details',exact:true}).click()
  await profiles.getByRole('button',{name:'Save credential profile',exact:true}).click()
  await expect(profiles.getByRole('status')).toContainText('Credential profile saved.')
  expect(writes[1].connectionString).toContain('Server="readonly-server";')
  await expect(profiles.getByLabel('Replacement connection string')).toHaveValue('')
})
