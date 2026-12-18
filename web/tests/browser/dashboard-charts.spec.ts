import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

const day=86400000,now=Date.now(),iso=(days:number)=>new Date(now+days*day).toISOString()
const scope={workspaceId:'project:test-project',name:'Project',generatedAtUtc:new Date(now).toISOString(),approvals:[{id:'approval',mode:'Apply',requestedBy:'Reviewer',createdAtUtc:iso(-0.1)}],
  recentRuns:[{id:'new',mode:'Apply',status:'Failed',requestedBy:'Author',createdAtUtc:iso(-0.1)},{id:'mid',mode:'Apply',status:'Succeeded',requestedBy:'Author',createdAtUtc:iso(-1)},{id:'old',mode:'DryRunCompile',status:'Succeeded',requestedBy:'Operator',createdAtUtc:iso(-2)},{id:'open',mode:'Apply',status:'Queued',requestedBy:'Author',createdAtUtc:iso(-0.05)}],
  failedChecks:[{id:'check',assertionId:'Expected rows',phase:'Post',status:'Failed'}],staleSnapshots:[],captures:[],driftSignals:[{id:'drift',addedCount:2,changedCount:0,removedCount:1,detectedAtUtc:iso(-0.5)}],
  connections:[{id:'target',name:'Development',profiles:[{id:'denied',name:'Deploy profile',status:'PermissionDenied',checkedAtUtc:iso(-0.01)},{id:'down',name:'Read profile',status:'Unreachable',checkedAtUtc:iso(-0.01)},{id:'never',name:'Spare profile',status:'NeverProbed'}]}],
  expiringCredentials:[{id:'soon',name:'Deploy login',disabled:false,expired:false,expiresAtUtc:iso(4)},{id:'gone',name:'Old login',disabled:false,expired:true,expiresAtUtc:iso(-2)}],
  maintenance:[{environment:'Production',maintenanceWindows:[{startUtc:iso(1),endUtc:iso(1.2)}],freezes:[{startUtc:iso(3),endUtc:iso(5)}]}],sandboxes:[],truncated:{}}

async function open(page:any){
  await page.route('**/api/**',(route:any)=>new URL(route.request().url()).pathname==='/api/dashboard'?route.fulfill({json:{workspaces:[scope],truncated:false}}):route.fulfill({json:[]}))
  await mockWorkspaceApi(page);await page.goto('/#dashboard')
  return page.getByRole('region',{name:'Dashboard for Project',exact:true})
}

test('dashboard charts give every graphic a text equivalent and never rely on colour alone',async({page})=>{
  const region=await open(page)
  const tiles=region.getByRole('list',{name:'Attention summary',exact:true})
  await expect(tiles.getByRole('listitem')).toHaveCount(5)
  await expect(tiles.getByRole('listitem').filter({hasText:'Failed checks'})).toContainText('1')
  await expect(tiles.getByRole('listitem').filter({hasText:'Failed checks'})).toContainText('Needs attention')
  await expect(tiles.getByRole('listitem').filter({hasText:'Stale polling tasks'})).toContainText('All clear')

  await expect(region.getByRole('img',{name:'Run success rate: 67% of 3 finished runs',exact:true})).toBeVisible()
  await expect(region.getByRole('img',{name:'Recent run outcomes: 2 Succeeded, 1 Failed or needs reconciliation, 1 In progress',exact:true})).toBeVisible()
  const strip=region.getByRole('list',{name:'Recent runs, oldest to newest',exact:true}),cells=strip.getByRole('img')
  await expect(cells).toHaveCount(4)
  await expect(cells.first()).toHaveAccessibleName(/^Succeeded · DryRunCompile · Operator/)
  await expect(region.locator('.dash-readout')).toContainText('Latest: Queued · Apply · Author')
  await cells.nth(1).hover();await expect(region.locator('.dash-readout')).toContainText('Succeeded · Apply · Author')
  await cells.nth(2).focus();await expect(region.locator('.dash-readout')).toContainText('Failed · Apply · Author')

  const health=region.getByRole('img',{name:'Credential profile health: 1 Needs attention, 1 Failing, 1 Not current',exact:true})
  await expect(health).toBeVisible()
  await expect(region).toContainText('Deploy profile: PermissionDenied')
  await expect(region).toContainText('Read profile: Unreachable')
  await expect(region).toContainText('Spare profile: NeverProbed')

  await expect(region.getByRole('img',{name:'Deploy login: Expires in 4 days of a 30-day lookahead',exact:true})).toBeVisible()
  await expect(region.getByRole('img',{name:'Old login: Expired',exact:true})).toBeVisible()
  await expect(region.getByRole('img',{name:'Out-of-band drift: 2 added, 1 removed',exact:true})).toBeVisible()
  await expect(region.getByRole('img',{name:'Production: 1 upcoming windows, 1 freezes',exact:true})).toBeVisible()
  await expect(region.getByText('Maintenance window',{exact:true})).toBeVisible()
  await expect(region.getByText('Freeze',{exact:true})).toBeVisible()

  // The record lists stay available as the table view behind each graphic.
  await region.getByText('Run records',{exact:true}).click()
  await expect(region.getByText('DryRunCompile · Succeeded · Operator',{exact:false})).toBeVisible()
  await region.getByText('Window records',{exact:true}).click()
  await expect(region.getByText(/^Freeze: /)).toBeVisible()
})

test('dashboard charts reflow to a phone width without horizontal scrolling',async({page})=>{
  await page.setViewportSize({width:390,height:900})
  const region=await open(page)
  await expect(region.getByRole('list',{name:'Attention summary',exact:true})).toBeVisible()
  const overflow=await page.evaluate(()=>{const content=document.querySelector('.app-content')!,card=content.querySelector('.card')!;return Math.max(document.documentElement.scrollWidth-window.innerWidth,content.scrollWidth-content.clientWidth,card.scrollWidth-card.clientWidth)})
  expect(overflow).toBeLessThanOrEqual(0)
})
