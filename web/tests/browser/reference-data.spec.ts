import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('database tables use discovered primary keys and open edited forward SQL on the destination only',async({page},testInfo)=>{
  const writes:{path:string,body:any}[]=[]
  let executed=0
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'source',name:'Source',tags:[]},{id:'destination',name:'Destination',tags:[]}]})
    if(path==='/api/reference-data/targets/source/tables')return route.fulfill({json:[
      {schema:'dbo',table:'Child',keys:['TenantId','Id'],references:[{schema:'dbo',table:'Parent'}]},
      {schema:'dbo',table:'Parent',keys:['Id'],references:[]},
      {schema:'dbo',table:'NoKey',keys:[],references:[]}]})
    if(path==='/api/reference-data/compare-tables'){
      writes.push({path,body:route.request().postDataJSON()})
      return route.fulfill({json:{id:'batch',fingerprint:'batch-hash',inserts:2,updates:0,tables:['Parent','Child'].map(table=>({specification:{schema:'dbo',table,keys:table==='Child'?['TenantId','Id']:['Id']},columns:[{name:'Id',type:'int'}],changes:[{id:table,kind:'Insert',key:'[1]',before:null,after:['1']}]}))}})
    }
    if(path==='/api/reference-data/batch/migration'){
      writes.push({path,body:route.request().postDataJSON()})
      return route.fulfill({json:{fileName:'001_reference_data.sql',version:'001',objectCount:2,warnings:[],content:'-- +migrate Transaction Atomic\n-- +migrate Up\nINSERT INTO dbo.Parent VALUES(1);\nINSERT INTO dbo.Child VALUES(1);\n-- +migrate Down\nDELETE dbo.Child;\nDELETE dbo.Parent;'}})
    }
    if(path==='/api/queries'){executed++;return route.fulfill({json:[]})}
    if(path.endsWith('/catalog'))return route.fulfill({json:{tables:[],views:[],routines:[]}})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#referenceData')
  await expect(page.getByRole('button',{name:'Compare reference data',exact:true})).toBeDisabled()
  await expect(page.getByLabel('Select table dbo.NoKey')).toBeDisabled()
  await expect(page.getByText('Primary key: TenantId, Id',{exact:false})).toBeVisible()
  await page.getByLabel('Select table dbo.Child').check();await page.getByLabel('Select table dbo.Parent').check()
  await page.getByLabel('Filter tables').fill('Parent');await expect(page.getByLabel('Select table dbo.Child')).toHaveCount(0)
  await page.getByRole('button',{name:'Compare reference data',exact:true}).click()
  expect(writes[0].body).toEqual({sourceTargetId:'source',destinationTargetId:'destination',tables:[{schema:'dbo',table:'Child'},{schema:'dbo',table:'Parent'}],stringComparison:'Ordinal',maxRows:1000})
  await expect(page.getByText('Execution order: dbo.Parent → dbo.Child')).toBeVisible()
  await expect(page.getByLabel('Select Insert dbo.Parent [1]',{exact:true})).toBeChecked()
  await expect(page.getByLabel('Select Insert dbo.Child [1]',{exact:true})).toBeChecked()
  await expect(page.getByLabel('Allow explicitly selected deletes')).toHaveCount(0)
  await page.getByRole('button',{name:'Generate reviewed data migration',exact:true}).click()
  expect(writes[1].body).toEqual({fingerprint:'batch-hash',changeIds:['Parent','Child'],includeDeletes:false})
  await page.screenshot({path:testInfo.outputPath('reference-data.png'),fullPage:true})
  await page.getByLabel('Migration SQL').fill('-- +migrate Up\nINSERT INTO dbo.Parent VALUES(9);\n-- +migrate Down\nDELETE dbo.Parent;')
  await page.getByRole('button',{name:'Open update script in Query',exact:true}).click()
  await expect(page).toHaveURL(/#query$/)
  await expect(page.getByRole('checkbox',{name:'Destination',exact:true})).toBeChecked()
  await expect(page.getByRole('checkbox',{name:'Source',exact:true})).not.toBeChecked()
  await expect(page.locator('.query-document-context').last()).toHaveText('Autocomplete: Destination')
  await expect(page.locator('.monaco-editor').last()).toContainText('VALUES(9)')
  await expect(page.locator('.monaco-editor').last()).not.toContainText('DELETE')
  expect(executed).toBe(0)
  await page.getByRole('button',{name:'Reference Data',exact:true}).click()
  await expect(page.getByLabel('Migration SQL')).toHaveValue(/VALUES\(9\)/)
  await page.getByLabel('Select Insert dbo.Child [1]',{exact:true}).uncheck()
  await expect(page.getByRole('button',{name:'Open update script in Query',exact:true})).toHaveCount(0)
})

test('changing the source clears table selection and metadata errors remain actionable',async({page})=>{
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'source',name:'Source',tags:[]},{id:'destination',name:'Destination',tags:[]}]})
    if(path==='/api/reference-data/targets/source/tables')return route.fulfill({json:[{schema:'dbo',table:'Parent',keys:['Id'],references:[]}]})
    if(path==='/api/reference-data/targets/destination/tables')return route.fulfill({status:400,json:{message:'Reference-data metadata could not be loaded. Check database permissions and connectivity.'}})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#referenceData')
  await page.getByLabel('Select table dbo.Parent').check()
  await page.getByLabel('Reference source').selectOption('destination')
  await expect(page.getByText('0 tables selected')).toBeVisible()
  await expect(page.getByRole('alert')).toContainText('metadata could not be loaded')
  await expect(page.getByRole('button',{name:'Compare reference data',exact:true})).toBeDisabled()
})

test('reference data suggests tables and columns from the source database and stays free-form',async({page})=>{
  const explorer:string[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'source',name:'Source',tags:[]},{id:'destination',name:'Destination',tags:[]}]})
    if(path.startsWith('/api/explorer/'))explorer.push(path)
    if(path==='/api/explorer/targets/source/catalog')return route.fulfill({json:{tables:[{schema:'dbo',name:'Lookup',columnCount:5},{schema:'dbo',name:'LookupType',columnCount:2},{schema:'sales',name:'Region',columnCount:5}],views:[],routines:[]}})
    if(path==='/api/explorer/targets/source/objects/sales/Region')return route.fulfill({json:{columns:[
      {ordinal:1,name:'Id',type:'int',isNullable:false,isIdentity:true,isComputed:false,isGeneratedAlways:false},
      {ordinal:2,name:'Code',type:'nvarchar(20)',isNullable:true,isIdentity:false,isComputed:false,isGeneratedAlways:false},
      {ordinal:3,name:'Total',type:'int',isNullable:true,isIdentity:false,isComputed:true,isGeneratedAlways:false},
      {ordinal:4,name:'Version',type:'timestamp',isNullable:false,isIdentity:false,isComputed:false,isGeneratedAlways:false},
      {ordinal:5,name:'Note',type:'nvarchar(max)',isNullable:true,isIdentity:false,isComputed:false,isGeneratedAlways:false}],parameters:[]}})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#referenceData');await page.getByLabel('Manual single-table comparison',{exact:true}).check()
  const options=(name:string)=>page.getByRole('listbox',{name}).getByRole('option')
  const schema=page.getByLabel('Schema',{exact:true}),table=page.getByLabel('Table',{exact:true})
  const keys=page.getByLabel('Key columns (comma separated)',{exact:true}),ignored=page.getByLabel('Ignored columns (comma separated)',{exact:true})

  // The default schema narrows tables, and typing matches inside names. Arrow keys plus Enter pick.
  await table.click()
  await expect(options('Table suggestions')).toHaveText(['Lookup5 columns','LookupType2 columns'])
  await table.fill('type');await expect(options('Table suggestions')).toHaveText(['LookupType2 columns'])
  await table.press('ArrowDown');await table.press('Enter')
  await expect(table).toHaveValue('LookupType');await expect(page.getByRole('listbox')).toHaveCount(0)

  // An unedited schema lists every schema; picking one scopes the tables.
  await schema.click();await expect(options('Schema suggestions')).toHaveText(['dbo2 tables','sales1 table'])
  await options('Schema suggestions').filter({hasText:'sales'}).click()
  await expect(schema).toHaveValue('sales');await table.fill('');await table.click()
  await expect(options('Table suggestions')).toHaveText(['Region5 columns']);await options('Table suggestions').first().click()
  await expect(table).toHaveValue('Region');expect(explorer).toContain('/api/explorer/targets/source/objects/sales/Region')

  // Computed and rowversion columns are never offered; chosen keys leave the ignored list.
  await keys.click();await expect(options('Key columns (comma separated) suggestions')).toHaveText(['Idint · identity','Codenvarchar(20) · nullable','Notenvarchar(max) · nullable'])
  await options('Key columns (comma separated) suggestions').first().click();await expect(keys).toHaveValue('Id, ')
  await keys.pressSequentially('co');await keys.press('ArrowDown');await keys.press('Enter');await expect(keys).toHaveValue('Id, Code, ')
  await ignored.click();await expect(options('Ignored columns (comma separated) suggestions')).toHaveText(['Notenvarchar(max) · nullable'])
  await keys.click();await keys.press('Escape');await expect(page.getByRole('listbox')).toHaveCount(0)

  // Without a schema every table is offered with its schema, and picking one fills the schema in.
  await schema.fill('');await table.fill('');await table.click()
  await expect(options('Table suggestions')).toHaveText(['Lookupdbo','LookupTypedbo','Regionsales'])
  await options('Table suggestions').filter({hasText:'Lookup'}).first().click()
  await expect(schema).toHaveValue('dbo');await expect(table).toHaveValue('Lookup')

  // Unknown names are still accepted and compare stays available.
  await table.fill('Unlisted');await expect(page.getByRole('listbox')).toHaveCount(0)
  await keys.fill('Id');await expect(page.getByRole('button',{name:'Compare reference data',exact:true})).toBeEnabled()
})

test('reference data stays usable when table suggestions cannot be loaded',async({page})=>{
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'source',name:'Source',tags:[]},{id:'destination',name:'Destination',tags:[]}]})
    if(path.startsWith('/api/explorer/'))return route.fulfill({status:400,json:{message:'Database exploration failed: offline'}})
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#referenceData');await page.getByLabel('Manual single-table comparison',{exact:true}).check()
  await expect(page.getByText('Suggestions are unavailable',{exact:false})).toContainText('offline')
  await page.getByLabel('Table',{exact:true}).fill('Lookup');await page.getByLabel('Key columns (comma separated)',{exact:true}).fill('Id')
  await expect(page.getByRole('listbox')).toHaveCount(0)
  await expect(page.getByRole('button',{name:'Compare reference data',exact:true})).toBeEnabled()
})

test('reference data selects concrete rows, requires explicit deletes, and sends stale preview bindings',async({page})=>{
  const writes:any[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/targets')return route.fulfill({json:[{id:'source',name:'Source',tags:[]},{id:'destination',name:'Destination',tags:[]}]})
    if(path==='/api/reference-data/compare'){writes.push(route.request().postDataJSON());return route.fulfill({json:{id:'preview',fingerprint:'review-hash',columns:[{name:'Id',type:'int'},{name:'Value',type:'nvarchar'}],inserts:1,updates:0,deletes:1,changes:[{id:'insert',kind:'Insert',key:'1',before:null,after:['1','New']},{id:'delete',kind:'Delete',key:'2',before:['2','Old'],after:null}]}})}
    if(path==='/api/reference-data/preview/migration'){writes.push(route.request().postDataJSON());return route.fulfill({status:409,json:{message:'Compared data changed. Compare again before generating a migration.'}})}
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#referenceData');await page.getByLabel('Manual single-table comparison',{exact:true}).check()
  await page.getByLabel('Table',{exact:true}).fill('Lookup');await page.getByLabel('Key columns (comma separated)',{exact:true}).fill('Id')
  await page.getByRole('button',{name:'Compare reference data',exact:true}).click()
  await expect(page.getByLabel('Select Delete 2',{exact:true})).toBeDisabled()
  await expect(page.getByLabel('Select Insert 1',{exact:true})).toBeChecked()
  await page.getByLabel('Allow explicitly selected deletes',{exact:true}).check();await page.getByLabel('Select Delete 2',{exact:true}).check()
  await page.getByRole('button',{name:'Generate reviewed data migration',exact:true}).click()
  expect(writes[1]).toEqual({fingerprint:'review-hash',changeIds:['insert','delete'],includeDeletes:true})
  await expect(page.getByRole('alert')).toContainText('Compared data changed')
  await page.getByLabel('Table',{exact:true}).fill('Another')
  await expect(page.getByRole('button',{name:'Generate reviewed data migration',exact:true})).toHaveCount(0)
})
