import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('dashboard uses stored status and probes only an explicitly selected profile',async({page})=>{
  let probes:any[]=[],allRequested=false
  const scope={workspaceId:'project:test-project',name:'Project',approvals:[],recentRuns:[{id:'run',mode:'Apply',status:'Failed',requestedBy:'Author',createdAtUtc:'2026-10-20T08:00:00Z'}],failedChecks:[{id:'check',assertionId:'Expected rows',phase:'Post',status:'Failed'}],staleSnapshots:[],captures:[],driftSignals:[],connections:[{id:'target',name:'Development',profiles:[{id:'profile',name:'Authorized read profile',status:'NeverProbed'}]}],expiringCredentials:[],maintenance:[],sandboxes:[],truncated:{}}
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/dashboard'){allRequested=new URL(route.request().url()).searchParams.get('allWorkspaces')==='true';return route.fulfill({json:{workspaces:[scope],truncated:false}})}
    if(path==='/api/dashboard/probes'){probes.push(route.request().postDataJSON());return route.fulfill({json:{status:'PermissionDenied',durationMs:10}})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#dashboard');await expect(page.getByRole('heading',{name:'Dashboard',exact:true,level:2})).toBeVisible();await expect(page.getByRole('region',{name:'Dashboard for Project',exact:true})).toContainText('Expected rows');expect(probes).toEqual([])
  await page.getByText('Optional connection health probe',{exact:true}).click();const panel=page.getByRole('region',{name:'Optional connection health probe',exact:true}),button=panel.getByRole('button',{name:'Run optional health probe',exact:true})
  await expect(button).toBeDisabled();await panel.getByRole('combobox',{name:'Probe connection',exact:true}).selectOption('target');await expect(button).toBeDisabled();await panel.getByRole('combobox',{name:'Probe credential profile',exact:true}).selectOption('profile');await button.click();expect(probes).toEqual([{targetId:'target',profileId:'profile'}]);await expect(panel).toContainText('PermissionDenied · 10 ms');await expect(panel).toContainText('do not establish a database outage')
  await page.getByRole('checkbox',{name:'All my workspaces',exact:true}).check();await expect.poll(()=>allRequested).toBe(true);expect(probes).toHaveLength(1)
})
