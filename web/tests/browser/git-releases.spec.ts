import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('pinned Git releases use immutable artifacts through the standard deployment request',async({page})=>{
  let submitted:any
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'dev',name:'Development',tags:[]}]})
    if(path==='/api/migrations')return route.fulfill({json:[]})
    if(path==='/api/releases')return route.fulfill({json:[{id:'git-release',name:'Pinned Git release',sha256:'abcdef123456'}]})
    if(path==='/api/releases/git-release')return route.fulfill({json:{document:{selectedVersions:['0009'],parameters:[{name:'id',type:'Int',required:true,identifier:false}],migrations:[]}}})
    if(path==='/api/deployments'&&route.request().method()==='POST'){submitted=route.request().postDataJSON();return route.fulfill({json:{deploymentId:'run',status:'PendingApproval'}})}
    if(path==='/api/deployments/run')return route.fulfill({json:{id:'run',mode:'Apply',status:'PendingApproval',targets:[],logs:[],versions:['0009']}})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#deploy');await page.getByRole('button',{name:'Next: Migrations',exact:true}).click()
  await page.getByRole('radio',{name:'Immutable release',exact:true}).check()
  await page.getByRole('button',{name:'Next: Release',exact:true}).click()
  await page.getByRole('combobox',{name:'Immutable release',exact:true}).selectOption('git-release')
  await page.getByLabel('Release parameter id',{exact:true}).fill('42')
  await page.getByRole('button',{name:'Next: Connections',exact:true}).click()
  await page.getByRole('checkbox',{name:'Development',exact:true}).check()
  await page.getByRole('button',{name:'Request approval',exact:true}).click()
  await expect(page.getByRole('status')).toHaveText('Awaiting approval')
  expect(submitted).toMatchObject({releaseId:'git-release',versions:['0009'],parameters:{id:'42'},targetIds:['dev']})
})

test('Git delivery freezes file revisions before an explicit publish action',async({page})=>{
  const writes:any[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/migrations')return route.fulfill({json:[{file:'0001_generated.sql',version:'0001',revision:'r1',hasDown:true,modifiedAt:'2026-10-19T12:00:00Z'}]})
    if(path==='/api/workspace/repository-credentials')return route.fulfill({json:[{id:'credential',repositoryUrl:'https://dev.azure.com/org/project/_git/repo',disabled:false}]})
    if(path==='/api/git-releases/reviews'){
      if(route.request().method()==='POST'){writes.push(route.request().postDataJSON());return route.fulfill({json:{id:'delivery',fingerprint:'frozen',title:'Review generated migrations',status:'Prepared',reviewBranch:'sql-deploy/review/delivery'}})}
      return route.fulfill({json:[]})
    }
    if(path==='/api/git-releases/reviews/delivery/publish'){writes.push(route.request().postDataJSON());return route.fulfill({json:{id:'delivery',fingerprint:'frozen',title:'Review generated migrations',status:'Published',reviewBranch:'sql-deploy/review/delivery',pullRequestUrl:'https://dev.azure.com/org/project/_git/repo/pullrequest/1'}})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#migrations');await page.getByText('Git release sources and review branches',{exact:true}).click()
  await page.getByLabel('Release repository credential',{exact:true}).selectOption('credential')
  await page.getByLabel('Pinned commit SHA',{exact:true}).fill('a'.repeat(40))
  await page.locator('details').filter({hasText:'Git release sources and review branches'}).getByLabel('0001_generated.sql',{exact:true}).check()
  await page.getByRole('button',{name:'Freeze selected files for Git review',exact:true}).click()
  expect(writes[0].files).toEqual([{file:'0001_generated.sql',revision:'r1'}])
  expect(writes).toHaveLength(1)
  await page.getByRole('button',{name:'Publish review branch and draft PR',exact:true}).click()
  expect(writes[1]).toEqual({fingerprint:'frozen'})
  await expect(page.getByRole('link',{name:'Open draft pull request'})).toBeVisible()
})
