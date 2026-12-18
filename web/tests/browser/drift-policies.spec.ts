import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('drift exceptions bind exact findings and remediation freezes the reviewed file',async({page})=>{
  const key='View|dbo|V',policy={id:'policy',name:'Production baseline',environment:'prod',baselineSnapshotId:'baseline',revision:'policy-r1',enabled:true,definition:{targetIds:['target'],objectTypes:['View'],objectKeys:[]}}
  let observations:any[]=[],decision:any,freeze:any,paths:string[]=[]
  const finding={objectKey:key,type:'View',status:'Different',fingerprint:'finding-hash',excepted:false,acknowledged:false}
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname,method=route.request().method()
    if(method==='POST')paths.push(path)
    if(path==='/api/targets')return route.fulfill({json:[{id:'target',name:'Production',environment:'prod',tags:[]}]})
    if(path==='/api/fleet/status')return route.fulfill({json:{migrations:[],targets:[]}})
    if(path==='/api/schema-snapshots')return route.fulfill({json:[{id:'baseline',sourceTargetName:'Baseline',environment:'prod',objectTypes:['View']}]})
    if(path==='/api/drift-policies')return route.fulfill({json:{items:[policy]}})
    if(path==='/api/drift-policies/policy/observations')return route.fulfill({json:{items:observations}})
    if(path==='/api/drift-policies/policy/checks'){observations=[{id:'observation',policyId:'policy',status:'Drift',currentRevision:true,targetId:'target',fingerprint:'capture-hash',createdAtUtc:'2026-10-20T08:00:00Z',coverage:{scope:'Declared scope; coverage is incomplete.'},findings:[finding],decisions:[]}];return route.fulfill({json:observations})}
    if(path==='/api/drift-policies/observations/observation/decisions'){decision=route.request().postDataJSON();observations[0].findings=[{...finding,excepted:true}];return route.fulfill({json:{id:decision.id}})}
    if(path==='/api/drift-policies/observations/observation/migration')return route.fulfill({json:{fileName:'0001_remediation.sql',version:'0001',content:'-- +migrate Up\nCREATE OR ALTER VIEW dbo.V AS SELECT 1;\n-- +migrate Down\nCREATE OR ALTER VIEW dbo.V AS SELECT 2;',objectCount:1,warnings:[]}})
    if(path==='/api/migrations'&&method==='POST')return route.fulfill({json:{file:'0001_remediation.sql',version:'0001'}})
    if(path==='/api/migrations/0001_remediation.sql')return route.fulfill({json:{file:'0001_remediation.sql',version:'0001',revision:'saved-r1',content:'Reviewed SQL'}})
    if(path==='/api/drift-policies/observations/observation/release'){freeze=route.request().postDataJSON();return route.fulfill({json:{id:'frozen-release',sha256:'release-hash'}})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#fleet');await page.getByRole('tab',{name:'Drift policies',exact:true}).click();const panel=page.getByRole('region',{name:'Drift policies',exact:true})
  await panel.getByRole('combobox',{name:'Drift policy',exact:true}).selectOption('policy');await panel.getByRole('button',{name:'Check selected policy targets',exact:true}).click();await expect(panel).toContainText('coverage is incomplete')
  await panel.getByLabel('Decision or revocation reason',{exact:true}).fill('Accepted for one day');await panel.getByRole('button',{name:`Except ${key}`,exact:true}).click();await expect(panel).toContainText('excepted');expect(decision).toMatchObject({objectKey:key,fingerprint:'finding-hash',kind:'Exception',reason:'Accepted for one day'})
  await panel.getByRole('button',{name:'Draft reviewed drift remediation',exact:true}).click();await panel.getByRole('button',{name:'Save as migration',exact:true}).click();await panel.getByRole('button',{name:'Freeze reviewed remediation release',exact:true}).click()
  await expect(panel).toContainText('Frozen release frozen-release');expect(freeze).toEqual({review:{fingerprint:'capture-hash',objectKeys:[key],includeDrops:false},file:'0001_remediation.sql',revision:'saved-r1'});expect(paths.some(p=>p==='/api/deployments')).toBe(false)
})
