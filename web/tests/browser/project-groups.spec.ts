import { test,expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test('project group roles and environment grants save distinct scopes and revisions',async({page})=>{
  const sid='S-1-5-21-111-222-333-1001';let groups:any[]=[];let policies:any[]=[];const writes:any[]=[]
  await page.route('**/api/**',route=>{
    const request=route.request(),path=new URL(request.url()).pathname
    if(path==='/api/project-groups') {
      if(request.method()==='PUT'){const body=request.postDataJSON();writes.push({kind:'group',...body});const saved={groupSid:sid,groupName:body.group,permissions:'View, Query',revision:'group-one'};groups=[saved];return route.fulfill({json:saved})}
      return route.fulfill({json:groups})
    }
    if(path.startsWith('/api/project-groups/')&&request.method()==='DELETE'){groups=[];return route.fulfill({status:204})}
    if(path==='/api/workspace/members')return route.fulfill({json:[{id:'alice',name:'Alice',permissions:'All'}]})
    if(path==='/api/environment-policies') {
      if(request.method()==='PUT'){const body=request.postDataJSON();writes.push({kind:'policy',...body});const saved={...body,revision:'policy-one'};policies=[saved];return route.fulfill({json:saved})}
      return route.fulfill({json:policies})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#settings');await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  const membership=page.getByRole('region',{name:'Windows group membership',exact:true})
  await membership.getByLabel('Windows group or SID',{exact:true}).fill('DOMAIN\\DatabaseReaders')
  await membership.getByRole('combobox',{name:'Group project role',exact:true}).selectOption('QueryUser')
  await membership.getByRole('button',{name:'Save group mapping',exact:true}).click()
  await expect(membership.getByRole('status')).toContainText('Group mapping saved')
  await expect(membership).toContainText(sid)
  const policy=page.getByRole('region',{name:'Environment policies',exact:true});await policy.getByLabel('Environment name',{exact:true}).fill('prod')
  const grants=policy.getByRole('group',{name:'Environment action grants',exact:true})
  await grants.getByLabel('Restrict actions in this environment',{exact:true}).check()
  await grants.getByRole('combobox',{name:'Grant subject type',exact:true}).selectOption('Group')
  await grants.getByRole('combobox',{name:'Grant account or group',exact:true}).selectOption(sid)
  await grants.getByLabel('Deploy',{exact:true}).check()
  await grants.getByRole('button',{name:'Add environment grant',exact:true}).click()
  await policy.getByRole('button',{name:'Save environment policy',exact:true}).click()
  await expect(policy.getByRole('status')).toContainText('Policy saved')
  expect(writes.find(write=>write.kind==='group')).toMatchObject({group:'DOMAIN\\DatabaseReaders',role:'QueryUser'})
  expect(writes.find(write=>write.kind==='policy').rules.actionGrants).toEqual([{userId:null,groupSid:sid,permissions:'Query, Deploy'}])
  await membership.getByRole('button',{name:'Remove group mapping',exact:true}).click()
  await expect(membership.getByRole('row')).toHaveCount(1)
})

test('a changed group mapping keeps edits and reports its conflict',async({page})=>{
  await page.route('**/api/**',route=>{
    const request=route.request(),path=new URL(request.url()).pathname
    if(path==='/api/project-groups')return request.method()==='PUT'?route.fulfill({status:409,json:{message:'The group mapping changed. Reload before saving.'}}):route.fulfill({json:[{groupSid:'S-1-5-32-544',groupName:'Administrators',permissions:'All',revision:'original'}]})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#settings');await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  const membership=page.getByRole('region',{name:'Windows group membership',exact:true});await membership.getByRole('button',{name:'Edit group role',exact:true}).click()
  await membership.getByRole('combobox',{name:'Group project role',exact:true}).selectOption('QueryUser')
  await membership.getByRole('button',{name:'Save group mapping',exact:true}).click()
  await expect(membership.getByRole('alert')).toContainText('mapping changed')
  await expect(membership.getByRole('combobox',{name:'Group project role',exact:true})).toHaveValue('QueryUser')
})
