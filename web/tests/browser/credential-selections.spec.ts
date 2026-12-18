import { test, expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

test('an explicit operation credential follows query requests and can be reset',async({page})=>{
  await mockWorkspaceApi(page)
  await page.route('**/api/targets',route=>route.fulfill({json:[{id:'target',name:'Example',tags:[],connectionStringMasked:'********'}]}))
  await page.route('**/api/workspace/profiles/target',route=>route.fulfill({json:[
    {id:'read',name:'Read entry',purpose:'ReadOnly',isService:true,allowBackgroundUse:true,disabled:false},
    {id:'write',name:'Deploy entry',purpose:'ReadWrite',isService:true,allowBackgroundUse:true,disabled:false,headerColor:'#334455'},
    {id:'disabled',name:'Disabled entry',purpose:'ReadWrite',isService:true,allowBackgroundUse:true,disabled:true},
  ]}))
  await page.route('**/api/explorer/**',route=>route.fulfill({json:{tables:[],views:[],routines:[]}}))
  await page.route('**/api/queries',route=>route.fulfill({json:[]}))
  await page.goto('/')
  await page.getByRole('button',{name:'Credentials',exact:true}).click()
  await page.getByLabel('Selected operation profile').selectOption('write')
  await expect(page.getByRole('button',{name:'Credentials (1 selected)',exact:true})).toBeVisible()
  await expect(page.getByLabel('Selected operation profile').locator('option[value="disabled"]')).toHaveAttribute('disabled','')
  await page.keyboard.press('Escape')
  await expect(page.getByRole('region',{name:'Operation credentials',exact:true})).not.toBeVisible()
  await expect(page.getByRole('button',{name:'Credentials (1 selected)',exact:true})).toBeFocused()
  await page.getByRole('button',{name:'Query',exact:true}).click()
  await page.getByRole('textbox',{name:'SQL query editor'}).focus();await page.keyboard.press('Control+a');await page.keyboard.insertText('SELECT 1')
  const requested=page.waitForRequest(r=>r.url().endsWith('/api/queries'))
  await page.getByRole('button',{name:/Run query/}).click()
  expect((await requested).headers()['x-sqldeploy-profiles']).toBe(JSON.stringify({target:'write'}))
  await page.getByRole('button',{name:'Credentials (1 selected)',exact:true}).click()
  await expect(page.getByLabel('Selected operation profile')).toHaveValue('write')
  await page.getByRole('button',{name:'Reset credential selections',exact:true}).click()
  await page.getByRole('button',{name:'Close credentials',exact:true}).click()
  const reset=page.waitForRequest(r=>r.url().endsWith('/api/queries'))
  await page.getByRole('button',{name:/Run query/}).click()
  expect((await reset).headers()['x-sqldeploy-profiles']).toBeUndefined()
})

// Workspace controls stay together in the fixed header. Opening credentials
// must leave the page in place, including cached pages and narrow screens.
for(const viewport of [{width:1999,height:744},{width:1366,height:768},{width:1024,height:768},{width:800,height:700},{width:390,height:844},{width:320,height:568}]) {
  test(`credentials stay beside the workspace without shifting pages at ${viewport.width}×${viewport.height}`,async({page},testInfo)=>{
    await page.setViewportSize(viewport)
    await page.route('**/api/**',route=>{
      const path=new URL(route.request().url()).pathname
      if(path==='/api/targets')return route.fulfill({json:[{id:'target',name:'Example',tags:[],connectionStringMasked:'********'}]})
      if(path==='/api/auth/me')return route.fulfill({json:{name:'Tester',canApprove:true}})
      if(path==='/api/notifications/status')return route.fulfill({json:{webhook:false,email:false,events:[]}})
      if(path==='/api/fleet/status')return route.fulfill({json:{migrations:[],generatedAt:'2026-10-15T12:00:00Z',targets:[]}})
      return route.fulfill({json:[]})
    })
    await mockWorkspaceApi(page)
    await page.goto('/')
    for(const id of ['targets','query','fleet','deploy','migrations','approvals','pipelines','history','schemaCompare','schemaSnapshots','databaseClone','mcp','settings']) {
      await page.evaluate(id=>{window.location.hash=id},id)
      await expect(page.locator('.app-content')).toHaveAttribute('data-page',id)
      const button=page.getByRole('button',{name:'Credentials',exact:true})
      const selector=await page.getByLabel('Active workspace',{exact:true}).boundingBox()
      const trigger=await button.boundingBox()
      expect(Math.abs(trigger!.y+trigger!.height/2-selector!.y-selector!.height/2)).toBeLessThan(1)
      const content=page.locator('.app-content')
      const pageTop=await content.evaluate(main=>{
        const current=[...main.children].find(child=>!(child as HTMLElement).hidden) as HTMLElement
        return current.getBoundingClientRect().top
      })
      await button.click()
      const panel=page.getByRole('region',{name:'Operation credentials',exact:true})
      await expect(panel).toBeVisible()
      const bounds=(await panel.boundingBox())!
      expect(bounds.x).toBeGreaterThanOrEqual(0)
      expect(bounds.x+bounds.width).toBeLessThanOrEqual(viewport.width)
      expect(bounds.y+bounds.height).toBeLessThanOrEqual(viewport.height)
      expect(await page.locator('.workspace-header').evaluate(header=>header.getBoundingClientRect().height)).toBe(64)
      expect(await content.evaluate(main=>([...main.children].find(child=>!(child as HTMLElement).hidden) as HTMLElement).getBoundingClientRect().top)).toBe(pageTop)
      if(id==='targets' && [1366,390].includes(viewport.width))await page.screenshot({path:testInfo.outputPath(`credentials-${viewport.width}.png`)})
      await page.locator('.workspace-location h1').click()
      await expect(panel).not.toBeVisible()
    }
  })
}
