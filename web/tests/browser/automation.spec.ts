import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('CI identities have explicit targets, bounded permissions and a dismissible one-time token',async({page})=>{
  let created:any;let identities:any[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'one',name:'Allowed database',tags:[]},{id:'two',name:'Other database',tags:[]}]})
    if(path==='/api/automation/identities'){
      if(route.request().method()==='POST'){created=route.request().postDataJSON();identities=[{...created,id:'identity',serviceUserId:'service-user',disabled:false,revision:'r1'}];return route.fulfill({json:{...identities[0],token:'one-time-token'}})}
      return route.fulfill({json:identities})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#settings');await page.getByRole('tab',{name:'CI automation',exact:true}).click()
  const section=page.getByRole('region',{name:'CI service identities',exact:true})
  await section.getByLabel('Service identity name',{exact:true}).fill('Release bot')
  await section.getByLabel('Allowed database',{exact:true}).check();await section.getByLabel('Allow release/plan/deployment submission',{exact:true}).check()
  await section.getByRole('button',{name:'Create scoped service identity',exact:true}).click()
  expect(created).toMatchObject({name:'Release bot',targetIds:['one'],permissions:'View, Query, Deploy'})
  await expect(section.getByLabel('New service token',{exact:true})).toHaveValue('one-time-token')
  await section.getByRole('button',{name:'Dismiss token',exact:true}).click()
  await expect(section.getByLabel('New service token',{exact:true})).toHaveCount(0)
  await expect(section).toContainText('service-user')
})
