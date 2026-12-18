import { test,expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test('project administrators edit checks windows and approval rules with revision protection',async({page})=>{
  let saved:any;let conflict=false;const writes:any[]=[]
  await page.route('**/api/**',route=>{
    const request=route.request(),path=new URL(request.url()).pathname
    if(path==='/api/environment-policies') {
      if(request.method()==='PUT') {
        const body=request.postDataJSON();writes.push(body)
        if(conflict)return route.fulfill({status:409,json:{message:'The policy changed. Reload before saving.'}})
        saved={...body,environment:body.environment.trim().toLowerCase(),revision:'revision-one'};return route.fulfill({json:saved})
      }
      return route.fulfill({json:saved?[saved]:[]})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#settings')
  await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  const policies=page.getByRole('region',{name:'Environment policies',exact:true})
  await policies.getByLabel('Environment name',{exact:true}).fill('Prod')
  await policies.getByLabel('Required approvers',{exact:true}).fill('2')
  await policies.getByLabel('Windows approver groups (one per line)',{exact:true}).fill(' DOMAIN\\Release\n')
  await policies.getByLabel('Require post-deployment SQL checks',{exact:true}).check()
  const windows=policies.getByRole('group',{name:'Maintenance windows',exact:true})
  await windows.getByLabel('Start UTC',{exact:true}).fill('2026-12-01T20:00')
  await windows.getByLabel('End UTC',{exact:true}).fill('2026-12-01T22:00')
  await windows.getByRole('button',{name:'Add maintenance windows interval',exact:true}).click()
  await policies.getByRole('button',{name:'Save environment policy',exact:true}).click()
  await expect(policies.getByRole('status')).toContainText('Policy saved')
  expect(writes[0].rules.approvalsRequired).toBe(2);expect(writes[0].rules.approverGroups).toEqual(['DOMAIN\\Release'])
  expect(writes[0].rules.requirePostchecks).toBe(true);expect(writes[0].rules.maintenanceWindows[0].startUtc).toBe('2026-12-01T20:00:00.000Z')
  await policies.getByRole('button',{name:'Edit prod policy',exact:true}).click()
  await expect(policies.getByLabel('Environment name',{exact:true})).toBeDisabled()
  conflict=true;await policies.getByLabel('Required approvers',{exact:true}).fill('3')
  await policies.getByRole('button',{name:'Save environment policy',exact:true}).click()
  await expect(policies.getByRole('alert')).toContainText('policy changed')
  expect(writes[1].revision).toBe('revision-one');await expect(policies.getByLabel('Required approvers',{exact:true})).toHaveValue('3')
})

test('partial approval stays pending and explains the remaining environment quorum',async({page})=>{
  const deployment={id:'pending',mode:'Apply',status:'PendingApproval',requestedBy:'Alice',createdAt:'2026-10-19T08:00:00Z',targetCount:1}
  const plan={policyVersion:'policy-hash',parameters:[],identifiers:{},profiles:[],targets:[],policies:[{environment:'prod',revision:'revision',rules:{approvalsRequired:2,approvalExpiryMinutes:60,approverGroups:['Releases'],independentApprover:true,requirePrechecks:true,requirePostchecks:true,maximumRisk:'NoHigh'}}]}
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/auth/me')return route.fulfill({json:{name:'Tester',canApprove:true}})
    if(path==='/api/deployments')return route.fulfill({json:[deployment]})
    if(path==='/api/deployments/pending/approve')return route.fulfill({json:{deploymentId:'pending',status:'PendingApproval',policyApprovals:[{environment:'prod',approved:1,required:2}]}})
    if(path==='/api/deployments/pending/preview')return route.fulfill({json:{...deployment,targets:[],migrations:[],plan}})
    if(path==='/api/deployments/pending/approvals')return route.fulfill({json:[{id:'approval',userName:'Tester',environments:['prod'],approvedAtUtc:'2026-10-19T08:00:00Z',expiresAtUtc:'2026-10-19T09:00:00Z'}]})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#approvals')
  await page.getByRole('button',{name:'Approve & run',exact:true}).click()
  await expect(page.getByRole('status')).toContainText('prod: 1 of 2 approvals')
  await expect(page.getByRole('heading',{name:'Pending Approvals',exact:true})).toBeVisible()
  await page.getByRole('button',{name:'Preview',exact:true}).click()
  await page.getByText('Reviewed environment policies',{exact:true}).click()
  await expect(page.locator('.approval-preview-row')).toContainText('2 approver(s)')
  await page.getByRole('button',{name:'View recorded approvals',exact:true}).click()
  await expect(page.getByLabel('Recorded approvals')).toContainText('Tester · prod')
})
