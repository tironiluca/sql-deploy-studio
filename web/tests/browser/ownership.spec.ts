import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('ownership transfer requires an impact review and invalidates it when selection changes',async({page})=>{
  const requests:any[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'one',name:'Database one',tags:[]},{id:'two',name:'Database two',tags:[]}]})
    if(path==='/api/ownership/preview'){requests.push(route.request().postDataJSON());return route.fulfill({json:{id:'review',fingerprint:'hash',expiresAtUtc:'2026-10-19T18:00:00Z',counts:{connections:requests.at(-1).targetIds.length,credentialProfiles:2},blockers:[],warnings:['Credential profiles will be disabled. History stays in the original workspace.']}})}
    if(path==='/api/ownership/review/apply'){requests.push(route.request().postDataJSON());return route.fulfill({status:204})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page)
  await page.route('**/api/workspace/session',route=>route.fulfill({json:{userId:'alice',name:'Alice',workspaceId:'project:source',isAdministrator:false,workspaces:[{id:'project:source',name:'Source',permissions:'All'},{id:'project:destination',name:'Destination',permissions:'All'}]}}))
  await page.goto('/#settings');await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  await page.getByLabel('Transfer destination',{exact:true}).selectOption('project:destination')
  await page.getByLabel('Connection: Database one',{exact:true}).check()
  await expect(page.getByRole('button',{name:'Confirm reviewed action'})).toHaveCount(0)
  await page.getByRole('button',{name:'Review ownership transfer',exact:true}).click()
  await expect(page.getByRole('region',{name:'Ownership impact review'})).toContainText('Credential profiles will be disabled')
  await page.getByLabel('Connection: Database two',{exact:true}).check()
  await expect(page.getByRole('button',{name:'Confirm reviewed action'})).toHaveCount(0)
  await page.getByRole('button',{name:'Review ownership transfer',exact:true}).click()
  await page.getByRole('button',{name:'Confirm reviewed action'}).click()
  expect(requests[1]).toMatchObject({action:'Transfer',targetIds:['one','two'],destinationWorkspace:'project:destination'})
  expect(requests[2]).toEqual({fingerprint:'hash'})
})

test('a blocked membership removal cannot be confirmed',async({page})=>{
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/workspace/members')return route.fulfill({json:[{id:'alice',name:'Alice',permissions:'All'}]})
    if(path==='/api/ownership/preview')return route.fulfill({json:{id:'review',fingerprint:'hash',expiresAtUtc:'2026-10-19T18:00:00Z',counts:{memberships:1},blockers:['Assign another active direct project administrator.'],warnings:[]}})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#settings');await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  await page.getByRole('button',{name:'Review member removal',exact:true}).click()
  await expect(page.getByRole('alert')).toContainText('Assign another active direct project administrator')
  await expect(page.getByRole('button',{name:'Confirm reviewed action'})).toBeDisabled()
})
