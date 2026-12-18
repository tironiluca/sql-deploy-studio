import {test,expect} from '@playwright/test'
import {mockWorkspaceApi} from './workspace-mocks'

test('team review binds the displayed hashes and renders comments as plain text',async({page})=>{
  let posted:any,entries:any[]=[]
  await page.route('**/api/**',route=>{
    const path=new URL(route.request().url()).pathname
    if(path==='/api/deployments')return route.fulfill({json:[{id:'run',status:'PendingApproval',mode:'Apply',requestedBy:'Author',createdAt:'2026-10-20T08:00:00Z',targetCount:1}]})
    if(path==='/api/deployments/run/preview')return route.fulfill({json:{id:'run',mode:'Apply',requestedBy:'Author',targets:[],migrations:[],releaseId:'release',releaseSha256:'release-hash'}})
    if(path==='/api/deployments/run/reviews'){
      if(route.request().method()==='POST'){posted=route.request().postDataJSON();entries=[{id:1,authorName:'Reviewer',createdAt:'2026-10-20T08:00:00Z',...posted}];return route.fulfill({json:entries[0]})}
      return route.fulfill({json:{items:entries,releaseSha256:'release-hash',planSha256:'plan-hash'}})
    }
    return route.fulfill({json:[]})
  })
  await mockWorkspaceApi(page);await page.goto('/#approvals');await page.getByRole('button',{name:'Preview',exact:true}).click();await page.getByText('Team review and release record',{exact:true}).click()
  const panel=page.getByRole('region',{name:'Team review and release record',exact:true})
  await panel.getByLabel('Review text',{exact:true}).fill('<img src=x onerror=alert(1)> Review this change')
  await panel.getByRole('button',{name:'Add review record',exact:true}).click()
  expect(posted).toMatchObject({kind:'Comment',body:'<img src=x onerror=alert(1)> Review this change',releaseSha256:'release-hash',planSha256:'plan-hash'});expect(posted.clientMutationId).toMatch(/^[a-f0-9-]{36}$/)
  await expect(panel).toContainText('<img src=x onerror=alert(1)>');await expect(panel.locator('img')).toHaveCount(0)
  await expect(panel).toContainText('Reviewer decisions are advisory')
})
