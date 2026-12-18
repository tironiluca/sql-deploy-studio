import { test, expect } from '@playwright/test'
import { mockWorkspaceApi } from './workspace-mocks'

for (const kind of ['account', 'group'] as const) {
  test(`creates an empty shared workspace with a Windows ${kind} grant`, async ({page}) => {
    const personal = {id:'user:owner',name:'My workspace',permissions:'All'}
    const project = {id:'project:team',name:'Database team',permissions:'All'}
    const posts:unknown[]=[]
    await page.route('**/api/**', route=>route.fulfill({json:[]}))
    await mockWorkspaceApi(page)
    await page.route('**/api/workspace/session', route=>route.fulfill({json:{
      userId:'owner', name:'DOMAIN\\Owner', isAdministrator:false, directorySharingAvailable:true,
      workspaceId:route.request().headers()['x-sqldeploy-workspace']===project.id ? project.id : personal.id,
      workspaces: posts.length ? [personal,project] : [personal],
    }}))
    await page.route('**/api/workspace/projects', route=>{
      posts.push(route.request().postDataJSON())
      return route.fulfill({json:{name:project.name,workspaceId:project.id}})
    })
    await page.setViewportSize({width:390,height:844})
    await page.goto('/#settings')
    await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
    const form=page.getByRole('form',{name:'Create a shared workspace'})
    await form.getByLabel('New project name').fill(project.name)
    await form.getByLabel('Share at creation').selectOption(kind)
    await expect(form.getByLabel('Initial project role')).toHaveValue('Viewer')
    await expect(form.getByRole('button',{name:'Create and share workspace'})).toBeDisabled()
    const principal=kind==='account' ? 'DOMAIN\\Colleague' : 'DOMAIN\\DatabaseReaders'
    await form.getByLabel(kind==='account' ? 'Colleague Windows account' : 'AD security group or SID').fill(principal)
    await form.getByRole('button',{name:'Create and share workspace'}).click()
    await expect(page.getByRole('status')).toContainText('Workspace Database team created.')
    expect(posts).toEqual([{name:project.name, initialAccess:{kind,principal,role:'Viewer'}}])
    await expect(page.getByLabel('Active workspace')).toHaveValue(personal.id)
    expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(390)
    await page.getByRole('button',{name:'Open Database team',exact:true}).click()
    await expect(page.getByLabel('Active workspace')).toHaveValue(project.id)
  })
}

test('standalone still creates local projects without showing AD sharing', async ({page}) => {
  await page.route('**/api/**', route=>route.fulfill({json:[]}))
  await mockWorkspaceApi(page)
  await page.route('**/api/workspace/session', route=>route.fulfill({json:{
    userId:'owner',name:'Local user',workspaceId:'user:owner',isAdministrator:false,directorySharingAvailable:false,
    workspaces:[{id:'user:owner',name:'My workspace',permissions:'All'}],
  }}))
  await page.goto('/#settings')
  await page.getByRole('tab',{name:'Projects and sharing',exact:true}).click()
  const form=page.getByRole('form',{name:'Create a shared workspace'})
  await expect(form.getByLabel('Share at creation')).toHaveCount(0)
  await expect(form.getByRole('button',{name:'Create project'})).toBeVisible()
})
