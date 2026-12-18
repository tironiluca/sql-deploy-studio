import type { Page } from '@playwright/test'

// Returns the saved account preferences by key so a test can read back what the page wrote.
export async function mockWorkspaceApi(page:Page, initialSqlPreferences:any=null, otherPreferences:Record<string,any>={}) {
  const values=new Map<string,{value:any,revision:string|null}>([['sql',{value:initialSqlPreferences,revision:initialSqlPreferences ? 'initial':null}],
    ...Object.entries(otherPreferences).map(([key,value])=>[key,{value,revision:'initial'}] as [string,{value:any,revision:string|null}])])
  await page.route('**/api/workspace/session', route=>route.fulfill({json:{
    userId:'test-user',name:'Tester',workspaceId:'project:test-project',isAdministrator:false,
    workspaces:[{id:'project:test-project',name:'Test project',permissions:'All'}],
  }}))
  await page.route('**/api/account/preferences/**',route=>{
    const key=new URL(route.request().url()).pathname.split('/').at(-1)!
    if(route.request().method()==='PUT') {
      const value={value:route.request().postDataJSON().value,revision:'test-revision'};values.set(key,value)
      return route.fulfill({json:{revision:value.revision}})
    }
    return route.fulfill({json:values.get(key) ?? {value:null,revision:null}})
  })
  await page.route('**/api/account/queries',route=>route.fulfill({json:[]}))
  return values
}
