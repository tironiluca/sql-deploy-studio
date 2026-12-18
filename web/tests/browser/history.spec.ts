import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'

const deployments = [
  { id:'new', mode:'Apply', status:'RolledBack', requestedBy:'Tester', createdAt:'2026-10-06T12:00:00Z', targetCount:2 },
  { id:'old', mode:'Apply', status:'Succeeded', requestedBy:'Earlier user', createdAt:'2026-10-01T12:00:00Z', targetCount:1 },
]
const scripts = [
  { id:'up-dev', targetId:'dev', targetName:'Development', version:'0001', fileName:'0001_test.sql', direction:'Up', sql:"SELECT '<script>alert(1)</script>';\nGO\nSELECT 1;", capturedAt:'2026-10-06T12:00:01Z' },
  { id:'up-qa', targetId:'qa', targetName:'QA', version:'0001', fileName:'0001_test.sql', direction:'Up', sql:'SELECT 1;', capturedAt:'2026-10-06T12:00:02Z' },
  { id:'down-dev', targetId:'dev', targetName:'Development', version:'0001', fileName:'0001_test.sql', direction:'Down', sql:'DROP TABLE dbo.Test;', capturedAt:'2026-10-06T12:00:03Z' },
]

async function setup(page:Page) {
  let scriptReads = 0
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/me') return route.fulfill({ json:{ name:'Tester', canApprove:false } })
    if (path === '/api/deployments') return route.fulfill({ json:deployments })
    for (const deployment of deployments) {
      if (path === `/api/deployments/${deployment.id}`) return route.fulfill({ json:{ ...deployment, versions:['0001'], targets:[], logs:[] } })
      if (path === `/api/deployments/${deployment.id}/scripts`) {
        scriptReads++
        return route.fulfill({ json:deployment.id === 'new' ? scripts : [] })
      }
    }
    return route.fulfill({ json:[] })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name:'History', exact:true }).click()
  await page.getByRole('row').filter({ hasText:'Tester' }).click()
  await page.getByRole('tab', { name:'Review & evidence', exact:true }).click()
  await expect(page.getByRole('button', { name:'View SQL scripts' })).toBeVisible()
  return { get scriptReads() { return scriptReads } }
}

test('loads scripts on demand, preserves exact SQL and filters apply and rollback by connection', async ({ page }, testInfo) => {
  const state = await setup(page)
  expect(state.scriptReads).toBe(0)
  await page.getByRole('button', { name:'View SQL scripts' }).click()
  await expect(page.locator('.history-script')).toHaveCount(3)
  const first = page.locator('.history-script').first()
  await first.locator('summary').click()
  await expect(first.locator('pre')).toHaveText(scripts[0].sql)
  await expect(first.locator('script')).toHaveCount(0)
  await page.getByLabel('Script connection').selectOption('dev')
  await expect(page.locator('.history-script')).toHaveCount(2)
  await expect(page.locator('.history-script').last()).toContainText('Down 0001')
  await page.locator('.history-script').last().locator('summary').click()
  await expect(page.getByLabel('SQL for Development Down 0001')).toHaveText('DROP TABLE dbo.Test;')
  await page.screenshot({ path:testInfo.outputPath('history-scripts-desktop.png'), fullPage:true })
  await page.setViewportSize({ width:390, height:844 })
  expect(await page.evaluate(()=>document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('history-scripts-mobile.png'), fullPage:true })
  await page.getByRole('row').filter({ hasText:'Earlier user' }).click()
  await page.getByRole('tab', { name:'Review & evidence', exact:true }).click()
  await expect(page.getByRole('button', { name:'View SQL scripts' })).toBeVisible()
  await page.getByRole('button', { name:'View SQL scripts' }).click()
  await expect(page.getByText(/No saved SQL scripts/)).toBeVisible()
  await expect(page.locator('.history-script')).toHaveCount(0)
})

test('can retry a failed script request', async ({ page }) => {
  await setup(page)
  await page.route('**/api/deployments/new/scripts', route => route.fulfill({ status:503, json:{ message:'Scripts temporarily unavailable.' } }))
  await page.getByRole('button', { name:'View SQL scripts' }).click()
  await expect(page.getByRole('alert')).toContainText('Scripts temporarily unavailable.')
  await page.route('**/api/deployments/new/scripts', route => route.fulfill({ json:scripts }))
  await page.getByRole('button', { name:'Retry scripts' }).click()
  await expect(page.locator('.history-script')).toHaveCount(3)
  await expect(page.getByRole('alert')).toHaveCount(0)
})

test('release export downloads the canonical artifact bytes',async({page})=>{
  await setup(page)
  const contentJson='{"FormatVersion":1,"Migrations":[]}'
  await page.route('**/api/deployments/new/release',route=>route.fulfill({json:{id:'release-one',name:'Frozen example',sha256:'abc123',contentJson,document:{migrations:[]}}}))
  await page.getByRole('button',{name:'View release artifact',exact:true}).click()
  await expect(page.getByLabel('Immutable release artifact')).toContainText('abc123')
  const downloading=page.waitForEvent('download')
  await page.getByRole('button',{name:'Export release artifact',exact:true}).click()
  const download=await downloading
  expect(download.suggestedFilename()).toBe('release-release-one.json')
  const stream=await download.createReadStream();const chunks:Buffer[]=[]
  for await(const chunk of stream!)chunks.push(chunk)
  expect(Buffer.concat(chunks).toString()).toBe(contentJson)
  await page.getByRole('row').filter({hasText:'Earlier user'}).click()
  await expect(page.getByRole('button',{name:'Export release artifact',exact:true})).toHaveCount(0)
})

test('reviewed plans display target steps, history and typed values',async({page})=>{
  await setup(page)
  const document={releaseId:'release',releaseSha256:'release-hash',policyVersion:'default-v1',parameters:[{name:'Id',type:'Int',value:42}],identifiers:{Table:'Users'},profiles:[{targetId:'dev',profileId:'entry',revision:'one',context:{profileName:'Deployment account'}}],targets:[{targetId:'dev',identity:{server:'host',database:'app'},history:[{version:'0001',hash:'old-hash'}],historySha256:'history-hash',preflight:[{code:'MetadataVisibility',passed:true,required:true,summary:'VIEW DEFINITION'}],schemaPreconditions:[{key:'Table|dbo|Users',exists:true,sha256:'schema-hash'}],steps:[{version:'0002',direction:'Up',sqlSha256:'sql-hash'}]}]}
  await page.route('**/api/deployments/new/plan',route=>route.fulfill({json:{id:'plan-one',sha256:'plan-hash',contentJson:JSON.stringify(document),document}}))
  await page.getByRole('button',{name:'View deployment plan',exact:true}).click()
  const plan=page.getByLabel('Reviewed deployment plan')
  await expect(plan).toContainText('plan-hash')
  await plan.getByText('host / app · 1 steps · Deployment account',{exact:true}).click()
  await expect(plan).toContainText('Up 0002')
  await expect(plan).toContainText('Applied: 0001')
  await expect(plan).toContainText('Passed · MetadataVisibility: VIEW DEFINITION')
  await expect(plan).toContainText('Table|dbo|Users')
  await plan.getByText('Reviewed parameter values',{exact:true}).click()
  await expect(plan).toContainText('Id (Int): 42')
  const downloading=page.waitForEvent('download');await plan.getByRole('button',{name:'Export deployment plan',exact:true}).click()
  expect((await downloading).suggestedFilename()).toBe('plan-plan-one.json')
})

test('interrupted runs explain reconciliation and show persisted execution attempts',async({page})=>{
  const interrupted={...deployments[0],status:'NeedsReconciliation'}
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/deployments')return route.fulfill({json:[interrupted]})
    if(path==='/api/deployments/new')return route.fulfill({json:{...interrupted,targets:[],logs:[],versions:[]}})
    if(path==='/api/deployments/new/steps')return route.fulfill({json:{steps:[]}})
    if(path==='/api/deployments/new/attempts')return route.fulfill({json:[{id:'attempt-1',state:'NeedsReconciliation',startedAtUtc:'2026-10-15T12:00:00Z',heartbeatAtUtc:'2026-10-15T12:01:00Z',finishedAtUtc:'2026-10-15T12:02:30Z'}]})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#history')
  await page.getByRole('row').filter({hasText:'Tester'}).click()
  await expect(page.getByRole('alert')).toContainText('SQL may have committed')
  await expect(page.getByRole('alert')).toContainText('will not retry automatically')
  await page.getByRole('tab',{name:'Recovery',exact:false}).click()
  await page.getByRole('button',{name:'Execution attempts',exact:true}).click()
  const attempts=page.getByRole('region',{name:'Execution attempts',exact:true})
  await expect(attempts.getByRole('cell',{name:'NeedsReconciliation',exact:true})).toBeVisible()
})

test('the step journal preserves partial work and requires explicit manual acknowledgement',async({page})=>{
  const partial={...deployments[0],status:'NeedsReconciliation'}
  let reviewed=false;const writes:any[]=[]
  const step={id:'step-1',targetName:'Development',version:'0001',direction:'Up',state:'NeedsReconciliation',transactionMode:'External',scriptHash:'A'.repeat(64),startedAtUtc:'2026-10-16T08:00:00Z',message:'The SQL effect requires inspection.'}
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/deployments')return route.fulfill({json:[partial]})
    if(path==='/api/deployments/new')return route.fulfill({json:{...partial,status:reviewed?'Failed':partial.status,targets:[],logs:[],versions:[]}})
    if(path==='/api/deployments/new/steps')return route.fulfill({json:{steps:[{...step,state:reviewed?'Reviewed':step.state}],reconciledAtUtc:reviewed?'2026-10-16T09:00:00Z':null,reconciledBy:reviewed?'Tester':null}})
    if(path==='/api/deployments/new/reconcile'){
      const body=route.request().postDataJSON();writes.push(body)
      if(!body.acknowledgeUnknown)return route.fulfill({status:409,json:{message:'Inspect SQL effects and repair migration history, then acknowledge the manual review.'}})
      reviewed=true;return route.fulfill({json:{status:'Failed'}})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#history')
  await page.getByRole('row').filter({hasText:'Tester'}).click()
  await page.getByRole('button',{name:'Review recovery',exact:true}).click()
  const journal=page.getByRole('region',{name:'Migration step journal',exact:true})
  await expect(journal.getByRole('cell',{name:'External',exact:true})).toBeVisible()
  const record=journal.getByRole('button',{name:'Check receipts and record review',exact:true})
  await expect(record).toBeDisabled()
  await journal.getByLabel('Recovery review notes').fill('Inspected SQL effects and repaired migration history.')
  await record.click()
  await expect(journal.getByRole('alert')).toContainText('acknowledge')
  expect(writes[0].acknowledgeUnknown).toBe(false)
  await journal.getByRole('checkbox').check();await record.click()
  await expect(journal.getByRole('status')).toContainText('Reviewed by Tester')
  expect(writes[1].notes).toContain('repaired migration history')
  await expect(record).toHaveCount(0)
})


test('validation evidence shows failed gates and their release plan and attempt',async({page})=>{
  await setup(page)
  await page.route('**/api/deployments/new/validation',route=>route.fulfill({json:[{id:'evidence-one',releaseId:'release-one',planId:'plan-one',attemptId:'attempt-one',targetId:'dev',targetName:'Development',assertionId:'row-count',phase:'Post',status:'Failed',evidence:'Scalar: 1',truncated:true,createdAtUtc:'2026-10-19T08:00:00Z'}]}))
  await page.getByRole('button',{name:'View validation evidence',exact:true}).click()
  const evidence=page.getByLabel('Validation evidence')
  await evidence.getByText('Development · Post · row-count · Failed · Truncated evidence',{exact:true}).click()
  await expect(evidence).toContainText('Scalar: 1')
  await expect(evidence).toContainText('Plan plan-one · Attempt attempt-one')
  await expect(evidence).toContainText('Failed checks stop promotion')
  await page.getByRole('row').filter({hasText:'Earlier user'}).click()
  await expect(page.getByText('Scalar: 1',{exact:true})).toHaveCount(0)
})
