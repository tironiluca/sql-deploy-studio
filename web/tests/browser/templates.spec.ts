import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('saved rollout templates keep definitions separate from run values and require a reviewed run',async({page})=>{
  const definition={release:{name:'Template',versions:['0001'],parameters:[{name:'Limit',type:'Int',required:true,identifier:false}],dependencies:[]},mode:'Apply',stages:[{name:'Dev',targetIds:['one']},{name:'Prod',targetIds:['two']}]}
  let items=[{id:'template',name:'Two environments',revision:'r1',definition}],saved:any,run:any,key=''
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname,method=route.request().method()
    if(path==='/api/targets')return route.fulfill({json:[{id:'one',name:'Development',tags:[]},{id:'two',name:'Production',tags:[]}]})
    if(path==='/api/templates')return route.fulfill({json:items})
    if(path==='/api/templates/template'&&method==='PUT'){saved=route.request().postDataJSON();items=[{id:'template',...saved,revision:'r2'}];return route.fulfill({json:items[0]})}
    if(path==='/api/templates/template/runs'){run=route.request().postDataJSON();key=route.request().headers()['idempotency-key'];return route.fulfill({json:{pipelineId:'pipeline',stageDeploymentIds:['first','second']}})}
    if(path==='/api/pipelines/pipeline')return route.fulfill({json:{id:'pipeline',mode:'Apply',status:'PendingApproval',stages:[]}})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#pipelines');await page.getByText('Saved rollout templates',{exact:true}).first().click()
  const panel=page.getByRole('region',{name:'Saved rollout templates',exact:true})
  await panel.getByLabel('Saved template',{exact:true}).selectOption('template')
  await panel.getByText('Query parameters (1)',{exact:true}).click();await panel.getByLabel('Value for Limit',{exact:true}).fill('12')
  await panel.getByRole('button',{name:'Update saved template',exact:true}).click()
  expect(saved.definition.release.parameters).toEqual(definition.release.parameters);expect(JSON.stringify(saved)).not.toContain('12')
  await panel.getByRole('button',{name:'Create reviewed pipeline from template',exact:true}).click()
  expect(run).toEqual({revision:'r2',parameters:{Limit:'12'}});expect(key).toMatch(/^template-/)
  await expect(panel).toContainText('normal approval process')
})

test('backfill drafts expose recovery limits and changed inputs invalidate the draft',async({page})=>{
  let generated:any
  await page.route('**/api/**',route=>{
    if(new URL(route.request().url()).pathname==='/api/templates/migration'){generated=route.request().postDataJSON();return route.fulfill({json:{fileName:'0002_backfill.sql',version:'0002',content:'-- +migrate Transaction External\n-- +migrate Up\nSELECT 1;\n-- +migrate Down\n',objectCount:1,warnings:['External chunks persist checkpoints. Reconcile before resuming.']}})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#migrations');await page.getByText('Expand, backfill and contract templates',{exact:true}).click()
  const panel=page.getByRole('region',{name:'Migration templates',exact:true})
  await panel.getByLabel('Migration template',{exact:true}).selectOption('Backfill');await panel.getByLabel('Template migration version',{exact:true}).fill('0002');await panel.getByLabel('Template table',{exact:true}).fill('Orders');await panel.getByLabel('Destination column',{exact:true}).fill('NewValue');await panel.getByLabel('Copy from column',{exact:true}).fill('OldValue')
  await panel.getByRole('button',{name:'Generate migration template draft',exact:true}).click()
  expect(generated).toMatchObject({kind:'Backfill',keyColumn:'Id',sourceColumn:'OldValue',batchSize:1000});expect(generated.backfillId).toMatch(/^[a-f0-9-]{36}$/)
  await expect(panel.getByRole('region',{name:'Migration draft',exact:true})).toContainText('Reconcile before resuming')
  await panel.getByLabel('Rows per chunk',{exact:true}).fill('10')
  await expect(panel.getByRole('region',{name:'Migration draft',exact:true})).toHaveCount(0)
})
