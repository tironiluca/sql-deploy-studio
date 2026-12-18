import { test,expect,type Page } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

const targets=['Dev','QA','Prod'].map(name=>({id:name.toLowerCase(),name,tags:[],connectionStringMasked:'********'}))
async function setup(page:Page,initialStatus?:string) {
  const writes:{path:string,body:any}[]=[];let created=!!initialStatus;let status=initialStatus ?? 'PendingApproval'
  const detail=()=>({id:'pipeline',label:'Progressive example',mode:'Apply',createdAt:'2026-10-19T08:00:00Z',requestedBy:'Tester',stages:[{stageIndex:0,stageName:'Canary',deploymentId:'canary',status:'Succeeded',targetCount:1},{stageIndex:1,stageName:'Batch 1',deploymentId:'batch',status,targetCount:1,observationUntilUtc:'2026-10-19T07:00:00Z'}]})
  await page.route('**/api/**',route=>{
    const request=route.request(),path=new URL(request.url()).pathname
    if(path==='/api/targets')return route.fulfill({json:targets})
    if(path==='/api/releases')return route.fulfill({json:[{id:'validated',name:'Validated release'},{id:'unchecked',name:'No checks release'}]})
    if(path.startsWith('/api/releases/'))return route.fulfill({json:{document:{parameters:path.endsWith('/validated')?[{name:'Minimum',type:'Int',required:true,identifier:false}]:[],assertions:path.endsWith('/validated')?[{phase:'Post'}]:[]}}})
    if(request.method()==='POST')writes.push({path,body:request.postData() ? request.postDataJSON():null})
    if(path==='/api/pipelines/progressive'){created=true;return route.fulfill({json:{pipelineId:'pipeline'}})}
    if(path==='/api/pipelines')return route.fulfill({json:created?[{...detail(),stageCount:2,overallStatus:status}]:[]})
    if(path==='/api/pipelines/pipeline')return route.fulfill({json:detail()})
    if(path==='/api/pipelines/pipeline/stages/batch/release'){status='PendingApproval';return route.fulfill({json:{status}})}
    if(path==='/api/deployments/batch/cancel'){status='Cancelled';return route.fulfill({json:{status}})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#pipelines');return writes
}

test('a progressive rollout previews cohorts and freezes typed values and controls',async({page})=>{
  const writes=await setup(page);const form=page.getByRole('region',{name:'Canary and progressive rollout',exact:true})
  await form.getByRole('combobox',{name:'Immutable release',exact:true}).selectOption('validated')
  await form.getByLabel('Minimum (Int)',{exact:true}).fill('12')
  for(const name of ['Dev','QA','Prod'])await form.getByLabel('Include '+name,{exact:true}).check()
  await form.getByLabel('Canary QA',{exact:true}).check()
  await form.getByLabel('Batch size',{exact:true}).fill('1')
  await form.getByLabel('Observation after each cohort (seconds)',{exact:true}).fill('60')
  await form.getByLabel('Pause for manual release between cohorts',{exact:true}).check()
  const preview=form.getByLabel('Progressive rollout preview',{exact:true})
  await expect(preview.getByRole('listitem')).toHaveText(['Canary: QA','Batch 1: Dev','Batch 2: Prod'])
  await form.getByRole('button',{name:'Create progressive rollout',exact:true}).click()
  await expect(form.getByRole('status')).toContainText('canary awaits its required approval')
  const request=writes.find(write=>write.path==='/api/pipelines/progressive')!.body
  expect(request.targetIds).toEqual(['dev','qa','prod']);expect(request.canaryTargetIds).toEqual(['qa']);expect(request.parameters.Minimum).toBe('12')
  expect(request.settings).toEqual({batchSize:1,observationSeconds:60,stopAfterFailures:1,pauseBetweenBatches:true})
})

test('a release without postchecks cannot start progressive rollout',async({page})=>{
  await setup(page);const form=page.getByRole('region',{name:'Canary and progressive rollout',exact:true})
  await form.getByRole('combobox',{name:'Immutable release',exact:true}).selectOption('unchecked')
  await form.getByLabel('Include Dev',{exact:true}).check();await form.getByLabel('Canary Dev',{exact:true}).check()
  await expect(form.getByRole('alert')).toContainText('no post-deployment SQL checks')
  await expect(form.getByRole('button',{name:'Create progressive rollout',exact:true})).toBeDisabled()
})

test('manual cohort release returns to approval and observation can cancel the remaining rollout',async({page})=>{
  const writes=await setup(page,'AwaitingRelease')
  await page.getByRole('row').filter({hasText:'Progressive example'}).click()
  await page.getByRole('button',{name:'Release cohort',exact:true}).click()
  await expect(page.locator('.pipeline-detail')).toContainText('PendingApproval')
  expect(writes.some(write=>write.path.endsWith('/stages/batch/release'))).toBe(true)
  expect(writes.some(write=>write.path.endsWith('/approve'))).toBe(false)
})

test('observation cancellation uses the deployment control and retains its status',async({page})=>{
  const writes=await setup(page,'Observing')
  await page.getByRole('row').filter({hasText:'Progressive example'}).click()
  await expect(page.locator('.pipeline-detail')).toContainText('Observation until')
  await expect(page.getByRole('button',{name:'Release cohort',exact:true})).toHaveCount(0)
  await page.getByRole('button',{name:'Cancel remaining rollout',exact:true}).click()
  await expect(page.locator('.pipeline-detail')).toContainText('Cancelled')
  expect(writes.some(write=>write.path==='/api/deployments/batch/cancel')).toBe(true)
})
