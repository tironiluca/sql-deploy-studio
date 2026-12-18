import { mockWorkspaceApi } from './workspace-mocks'
import { test, expect, type Page } from '@playwright/test'
import { DEFAULT_SQL_PREFERENCES } from '../../src/sql/preferences'
import { schemaObjectTypes } from '../../src/schemaObjectTypes'

const repositoryUrl = 'https://dev.azure.com/example/MES/_git/schema-history'
const pollingOptions = { objectTypes:schemaObjectTypes.map(([value]) => value), comparison:{ ...DEFAULT_SQL_PREFERENCES.schemaCompare.options, ignoreColumnCollation:true }, ignoreDefaultConstraintNames:true }
const task = { id:'sync-dev', targetId:'dev', alias:'dev-orders', pollIntervalMinutes:60, repositoryUrl, branch:'main', enabled:true, createdBy:'DOMAIN\\Tester', nextDueAtUtc:'2026-10-06T13:00:00Z', createdAtUtc:'2026-10-06T12:00:00Z', updatedAtUtc:'2026-10-06T12:00:00Z', options:pollingOptions }
const pausedTask = { ...task, id:'sync-qa', targetId:'qa', alias:'qa-orders', enabled:false, branch:'schema-history' }
const pendingRun = { id:'run-1', taskId:task.id, scheduledAtUtc:'2026-10-06T12:00:00Z', startedAtUtc:'2026-10-06T12:00:01Z', status:'Pending', objectCount:24, addedCount:0, changedCount:0, removedCount:0, attemptCount:2, retryAtUtc:'2026-10-06T12:15:00Z', error:'Remote temporarily unavailable.' }

const repositoryCredential = { id:'repository-profile', repositoryUrl, isService:false, allowBackgroundUse:false, disabled:false, revision:'repo-v1' }

async function setup(page:Page, initialTasks = [task, pausedTask], repositoryCredentials:typeof repositoryCredential[] = []) {
  const state = { tasks:[...initialTasks], writes:[] as { method:string, path:string, body:any }[], runs:[pendingRun] as any[], runReads:0, runQueued:false,
    queue:[] as { id:string, taskId:string, taskName:string, connectionName:string, branch:string, status:string, startedAtUtc:string, retryAtUtc?:string, captureAttemptCount:number, attemptCount:number, error?:string }[],
    queueReads:0, rejectedTasks:new Set<string>() }
  await page.route('**/api/**', async route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    const method = request.method()
    if (path === '/api/targets') return route.fulfill({ json:[{ id:'dev', name:'Development', tags:[] }, { id:'qa', name:'Quality Assurance', tags:[] }] })
    if (path === '/api/workspace/repository-credentials') return route.fulfill({ json:repositoryCredentials })
    if (!path.startsWith('/api/schema-polling/tasks')) return route.fulfill({ json:[] })
    if (path.endsWith('/queue')) { state.queueReads++; return route.fulfill({ json:state.queue }) }
    if (path.endsWith('/discover-branches')) {
      state.writes.push({ method, path, body:request.postDataJSON() })
      return route.fulfill({ json:{ branches:['main', 'schema-history'] } })
    }
    if (path.endsWith('/runs')) {
      state.runReads++
      return route.fulfill({ json:path.includes(task.id) ? state.runs : [] })
    }
    if (path === '/api/schema-polling/tasks/run-now') {
      const body = request.postDataJSON() as {taskIds:string[]}
      state.writes.push({ method, path, body })
      const results = body.taskIds.map(taskId => {
        if (state.rejectedTasks.has(taskId)) return { taskId, runId:null, statusCode:409, error:'A run for this task is already active.' }
        const queuedTask = state.tasks.find(item => item.id === taskId)!
        const runId = `manual-${taskId}`
        state.queue.push({ id:runId, taskId, taskName:queuedTask.alias, connectionName:'Development', branch:queuedTask.branch,
          status:'Capturing', startedAtUtc:pendingRun.startedAtUtc, captureAttemptCount:0, attemptCount:0 })
        return { taskId, runId, statusCode:202 }
      })
      return route.fulfill({ status:202, json:results })
    }
    if (path.endsWith('/run-now')) {
      state.writes.push({ method, path, body:null })
      state.runQueued = true
      return route.fulfill({ status:202, json:{ runId:'run-1' } })
    }
    if (method === 'GET') return route.fulfill({ json:state.tasks })
    const body = method === 'DELETE' ? null : request.postDataJSON()
    state.writes.push({ method, path, body })
    if (method === 'DELETE') {
      state.tasks = state.tasks.filter(t => !path.endsWith(t.id))
      return route.fulfill({ status:204 })
    }
    if (path.endsWith('/bulk')) {
      const { taskIds, objectTypes, comparison, ignoreDefaultConstraintNames, ...settings } = body
      state.tasks = state.tasks.map(t => taskIds.includes(t.id) ? { ...t, ...settings,
        ...((objectTypes || comparison || ignoreDefaultConstraintNames !== undefined) ? { options:{ ...(t as any).options,
          ...(objectTypes ? { objectTypes } : {}), ...(comparison ? { comparison } : {}),
          ...(ignoreDefaultConstraintNames !== undefined ? { ignoreDefaultConstraintNames } : {})
        } } : {})
      } : t)
      return route.fulfill({ json:state.tasks.filter(t => taskIds.includes(t.id)) })
    }
    const saved = { ...task, ...body, repositoryUrl:body.repositoryUrl.replace('example@', ''), id:method === 'POST' ? 'created' : path.split('/').pop() }
    // The API never returns the supplied token.
    delete saved.personalAccessToken
    state.tasks = method === 'POST' ? [...state.tasks, saved] : state.tasks.map(t => t.id === saved.id ? saved : t)
    return route.fulfill({ json:saved })
  })
  await mockWorkspaceApi(page); await page.goto('/')
  await page.getByRole('button', { name:'Git Sync', exact:true }).click()
  await expect(page.getByRole('button', { name:'Refresh tasks', exact:true })).toBeEnabled()
  return state
}

test('shows the live job queue across tasks independently of search and history', async ({ page }) => {
  const state = await setup(page)
  state.queue = [
    { ...pendingRun, taskName:task.alias, connectionName:'Development', branch:'main', captureAttemptCount:1 },
    { id:'qa-run', taskId:pausedTask.id, taskName:pausedTask.alias, connectionName:'Quality Assurance', branch:pausedTask.branch,
      status:'Pending', startedAtUtc:pendingRun.startedAtUtc, captureAttemptCount:1, attemptCount:0 },
  ]
  const queue = page.getByRole('region', { name:/Job queue/ })
  await queue.getByRole('button', { name:'Refresh queue' }).click()
  await expect(queue.getByRole('row', { name:/dev-orders/ })).toContainText('Git retry')
  await expect(queue.getByRole('row', { name:/qa-orders/ })).toContainText('Queued for Git')
  await page.setViewportSize({ width:390, height:900 })
  const scroller = queue.getByRole('region', { name:'Active Git Sync jobs' })
  expect(await scroller.evaluate(el => el.scrollWidth > el.clientWidth)).toBe(true)
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390)
  await page.getByRole('textbox', { name:'Search tasks' }).fill('qa-orders')
  await expect(page.getByRole('article', { name:'Task dev-orders' })).toHaveCount(0)
  await queue.getByRole('button', { name:'dev-orders' }).click()
  await expect(page.getByRole('region', { name:'Run history for dev-orders' })).toBeVisible()
  state.queue = []
  await expect(queue.getByText('No active jobs.')).toBeVisible({ timeout:9000 })
})

test('retries a queued run, confirms cancellation and starts a fresh capture from history', async ({ page }) => {
  const state = await setup(page)
  state.queue = [{ ...pendingRun, taskName:task.alias, connectionName:'Development', branch:'main', captureAttemptCount:1 }]
  const path = `/api/schema-polling/tasks/${task.id}/runs/${pendingRun.id}`
  const requests:string[] = []
  await page.route(`**${path}/*`, route => {
    const request = route.request()
    const url = new URL(request.url()).pathname
    requests.push(`${request.method()} ${url}`)
    if (url.endsWith('/cancel')) {
      state.queue = []
      state.runs = [{ ...pendingRun, status:'Cancelled', error:null, retryAtUtc:null }]
      return route.fulfill({ status:204 })
    }
    if (state.queue.length) {
      state.queue[0].status = 'Publishing'
      state.runs = [{ ...pendingRun, status:'Publishing', error:null }]
      return route.fulfill({ status:202, json:{ runId:pendingRun.id } })
    }
    state.runs.unshift({ ...pendingRun, id:'fresh', status:'Capturing', error:null })
    return route.fulfill({ status:202, json:{ runId:'fresh' } })
  })
  const queue = page.getByRole('region', { name:/Job queue/ })
  await queue.getByRole('button', { name:'Refresh queue' }).click()
  await queue.getByRole('button', { name:task.alias }).click()
  const history = page.getByRole('region', { name:/Run history for/ })
  await queue.getByRole('button', { name:'Retry now' }).click()
  await expect(history.getByText('Publishing to Git')).toBeVisible()
  await expect(queue.getByRole('button', { name:'Retry now' })).toHaveCount(0)
  await queue.getByRole('button', { name:'Cancel run' }).click()
  await queue.getByRole('button', { name:'Keep run' }).click()
  expect(requests).toEqual([`POST ${path}/retry`])
  await history.getByRole('button', { name:'Cancel run' }).click()
  await history.getByRole('button', { name:'Confirm cancel' }).click()
  await expect(queue.getByText('No active jobs.')).toBeVisible()
  await expect(history.getByText('Cancelled')).toBeVisible()
  await history.getByRole('button', { name:'Retry now' }).click()
  await expect(history.getByText('Capturing schema')).toBeVisible()
  await expect(history.getByText('Cancelled')).toBeVisible()
  expect(requests).toEqual([`POST ${path}/retry`, `POST ${path}/cancel`, `POST ${path}/retry`])
})

test('refreshes stale run actions after a conflict and hides controls during the push', async ({ page }) => {
  const state = await setup(page)
  state.runs = [{ ...pendingRun, status:'CaptureRetry' }]
  await page.route('**/runs/run-1/retry', route => {
    state.runs = [{ ...pendingRun, status:'Pushing', error:null }]
    return route.fulfill({ status:409, json:{ message:'The run changed.' } })
  })
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Run history' }).click()
  const history = page.getByRole('region', { name:/Run history for/ })
  await history.getByRole('button', { name:'Retry now' }).click()
  await expect(page.getByRole('alert')).toContainText('The run changed.')
  await expect(history.getByText('Pushing to Git')).toBeVisible()
  await expect(history.getByRole('button', { name:/Retry now|Cancel run/ })).toHaveCount(0)
})

test('runs multiple selected tasks and keeps only rejected tasks selected', async ({ page }) => {
  const third = { ...task, id:'sync-stage', alias:'stage-orders', branch:'stage' }
  const state = await setup(page, [task, pausedTask, third])
  state.rejectedTasks.add(pausedTask.id)
  await page.getByRole('button', { name:'Select visible tasks' }).click()
  await page.getByRole('textbox', { name:'Search tasks' }).fill('qa-orders')
  const selection = page.getByRole('region', { name:'Bulk Git Sync settings' })
  await expect(selection).toContainText('2 hidden by filter')
  await selection.getByRole('button', { name:'Run selected now' }).click()
  await expect(page.getByRole('status')).toContainText('2 runs queued')
  await expect(page.getByRole('alert')).toContainText('qa-orders · A run for this task is already active.')
  await expect(selection).toContainText('1 task selected')
  await expect(page.getByRole('checkbox', { name:'Select qa-orders' })).toBeChecked()
  await expect(page.getByRole('region', { name:'Active Git Sync jobs' }).getByRole('row', { name:/dev-orders/ })).toContainText('Queued for capture')
  await expect(page.getByRole('region', { name:'Active Git Sync jobs' }).getByRole('row', { name:/stage-orders/ })).toBeVisible()
  expect(state.writes).toEqual([{ method:'POST', path:'/api/schema-polling/tasks/run-now', body:{ taskIds:[task.id, pausedTask.id, third.id] } }])
})

test('clones task settings to a new connection and alias without changing the source', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Clone', exact:true }).click()
  await expect(page.getByRole('form', { name:'Clone Git Sync task' })).toBeVisible()
  await expect(page.getByLabel('Connection', { exact:true })).toHaveValue('')
  await expect(page.getByLabel('Task alias', { exact:true })).toHaveValue('')
  await expect(page.getByLabel('Saved Git repository')).toHaveValue(task.id)
  await expect(page.getByLabel('Personal access token')).not.toHaveAttribute('required')
  await page.getByLabel('Connection', { exact:true }).selectOption('dev')
  await page.getByLabel('Task alias', { exact:true }).fill('qa-copy')
  await page.getByRole('button', { name:'Clone task', exact:true }).click()
  await expect(page.getByRole('alert')).toContainText('Choose a different connection')
  expect(state.writes).toHaveLength(0)
  await page.getByLabel('Connection', { exact:true }).selectOption('qa')
  await page.getByRole('button', { name:'Clone task', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('Task cloned.')
  expect(state.writes).toEqual([{ method:'POST', path:'/api/schema-polling/tasks', body:{
    targetId:'qa', alias:'qa-copy', repositoryUrl, branch:task.branch, pollIntervalMinutes:task.pollIntervalMinutes,
    enabled:task.enabled, options:pollingOptions, personalAccessToken:'', credentialSourceTaskId:task.id,
  } }])
  expect(state.tasks.find(t=>t.id===task.id)).toEqual(task)
})

test('explains when automatic SQL credential selection is unavailable', async ({ page }) => {
  await setup(page)
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Clone', exact:true }).click()
  await page.getByLabel('Connection', { exact:true }).selectOption('qa')
  await expect(page.getByRole('status')).toContainText('No authorized SQL credential is available for automatic background use')
  await expect(page.getByRole('checkbox', { name:'Force update the selected SQL credential' })).toBeDisabled()
  await expect(page.getByText('No SQL credential profiles are available.', { exact:false })).toBeVisible()
})

const sqlProfile = { id:'sql-profile', name:'Personal SQL', purpose:'ReadOnly', ownerUserId:'test-user', isService:false,
  allowBackgroundUse:false, disabled:false, revision:'profile-v1', expiresAtUtc:'2099-01-01T00:00:00Z' }

test('confirms the only eligible SQL credential directly from the clone form', async ({ page }) => {
  const state = await setup(page)
  const updates:unknown[] = []
  await page.route('**/api/workspace/profiles/qa', route=>{
    if(route.request().method()==='GET') return route.fulfill({ json:[sqlProfile, { ...sqlProfile, id:'disabled', disabled:true }] })
    updates.push(route.request().postDataJSON())
    return route.fulfill({ json:{ id:sqlProfile.id, revision:'profile-v2' } })
  })
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Clone', exact:true }).click()
  await page.getByLabel('Connection', { exact:true }).selectOption('qa')
  const selector = page.getByLabel('SQL credential profile', { exact:true })
  const forceUpdate = page.getByRole('checkbox', { name:'Force update the selected SQL credential' })
  await expect(forceUpdate).toBeEnabled()
  await expect(forceUpdate.locator('..')).toContainText('Personal SQL')
  await forceUpdate.check()
  await expect(selector).toHaveValue(sqlProfile.id)
  expect(updates).toHaveLength(0)
  await page.getByLabel('Task alias', { exact:true }).fill('qa-copy')
  await page.getByRole('button', { name:'Clone task', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('Task cloned.')
  expect(updates).toEqual([{ ...sqlProfile, allowBackgroundUse:true }])
  expect(state.writes[0].body.profileId).toBe(sqlProfile.id)
})

test('does not automatically choose a credential when a background profile is available', async ({ page }) => {
  await setup(page)
  await page.route('**/api/workspace/profiles/qa', route=>route.fulfill({ json:[
    sqlProfile, { ...sqlProfile, id:'background-profile', allowBackgroundUse:true },
  ] }))
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Clone', exact:true }).click()
  await page.getByLabel('Connection', { exact:true }).selectOption('qa')
  const selector = page.getByLabel('SQL credential profile', { exact:true })
  await expect(selector.locator('option[value="background-profile"]')).toBeAttached()
  await expect(selector).toHaveValue('')
  await expect(page.getByRole('checkbox', { name:'Force update the selected SQL credential' })).toBeDisabled()
})

test('requires confirmation to update a SQL credential and binds that profile to the clone', async ({ page }) => {
  const state = await setup(page)
  const updates:unknown[] = []
  await page.route('**/api/workspace/profiles/qa', route=>{
    if(route.request().method()==='GET') return route.fulfill({ json:[sqlProfile,
      { ...sqlProfile, id:'other-profile', name:'Other SQL' },
      { ...sqlProfile, id:'disabled', name:'Disabled SQL', disabled:true },
      { ...sqlProfile, id:'expired', name:'Expired SQL', expiresAtUtc:'2000-01-01T00:00:00Z' }] })
    expect(route.request().headers()['content-type']).toBe('application/json')
    updates.push(route.request().postDataJSON())
    return route.fulfill({ json:{ id:sqlProfile.id, revision:'profile-v2' } })
  })
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Clone', exact:true }).click()
  await page.getByLabel('Connection', { exact:true }).selectOption('qa')
  const selector = page.getByLabel('SQL credential profile', { exact:true })
  await expect(selector).toBeEnabled()
  const forceUpdate = page.getByRole('checkbox', { name:'Force update the selected SQL credential' })
  await expect(forceUpdate).toBeVisible()
  await expect(forceUpdate).toBeDisabled()
  await expect(selector.locator('option[value="disabled"]')).toBeDisabled()
  await expect(selector.locator('option[value="expired"]')).toBeDisabled()
  await selector.selectOption(sqlProfile.id)
  await expect(forceUpdate).toBeEnabled()
  await page.getByLabel('Task alias', { exact:true }).fill('qa-copy')
  await page.getByRole('button', { name:'Clone task', exact:true }).click()
  await expect(page.getByRole('alert')).toContainText('Confirm the selected credential')
  expect(updates).toHaveLength(0)
  expect(state.writes).toHaveLength(0)
  await forceUpdate.check()
  await selector.selectOption('other-profile')
  await expect(forceUpdate).not.toBeChecked()
  await selector.selectOption(sqlProfile.id)
  await forceUpdate.check()
  await page.getByRole('button', { name:'Clone task', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('Task cloned.')
  expect(updates).toEqual([{ ...sqlProfile, allowBackgroundUse:true }])
  expect(state.writes[0].body.profileId).toBe(sqlProfile.id)
})

test('does not create a task when a confirmed credential update is rejected', async ({ page }) => {
  const state = await setup(page)
  await page.route('**/api/workspace/profiles/qa', route=>route.request().method()==='GET'
    ? route.fulfill({ json:[sqlProfile] })
    : route.fulfill({ status:409, json:{ message:'The credential profile changed. Refresh it.' } }))
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Clone', exact:true }).click()
  await page.getByLabel('Connection', { exact:true }).selectOption('qa')
  await page.getByLabel('SQL credential profile', { exact:true }).selectOption(sqlProfile.id)
  await page.getByLabel('Task alias', { exact:true }).fill('qa-copy')
  await page.getByRole('checkbox', { name:'Force update the selected SQL credential' }).check()
  await page.getByRole('button', { name:'Clone task', exact:true }).click()
  await expect(page.getByRole('alert')).toContainText('The credential profile changed.')
  expect(state.writes).toHaveLength(0)
})

test('confirms repository background use before saving a grant and discovering branches', async ({ page }) => {
  const state = await setup(page, [task], [repositoryCredential])
  const updates:unknown[] = []
  await page.route('**/api/workspace/repository-credentials', route=>{
    if(route.request().method()==='GET') return route.fulfill({ json:[repositoryCredential] })
    expect(route.request().headers()['content-type']).toBe('application/json')
    updates.push(route.request().postDataJSON())
    return route.fulfill({ json:{ id:repositoryCredential.id, revision:'repo-v2' } })
  })
  await page.getByRole('button', { name:'New task', exact:true }).click()
  await page.getByLabel('Repository credential profile', { exact:true }).selectOption(repositoryCredential.id)
  await page.getByRole('button', { name:'Discover branches', exact:true }).click()
  await expect(page.getByRole('alert')).toContainText('Confirm the repository credential')
  expect(updates).toHaveLength(0)
  expect(state.writes).toHaveLength(0)
  await page.getByRole('checkbox', { name:'Update the selected repository credential' }).check()
  await page.getByRole('button', { name:'Discover branches', exact:true }).click()
  await expect(page.getByText('2 branches found.', { exact:false })).toBeVisible()
  expect(updates).toEqual([{ ...repositoryCredential, allowBackgroundUse:true }])
  expect(state.writes[0].body.repositoryCredentialId).toBe(repositoryCredential.id)
  await page.getByLabel('Connection', { exact:true }).selectOption('qa')
  await page.getByLabel('Task alias', { exact:true }).fill('qa-copy')
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('Task created.')
  expect(updates).toHaveLength(1)
  expect(state.writes[1].body.repositoryCredentialId).toBe(repositoryCredential.id)
})

test('tasks can be searched and the responsive layout keeps history inside its scroll area', async ({ page }, testInfo) => {
  await setup(page)
  await expect(page.getByRole('form')).toHaveCount(0)
  await expect(page.getByRole('article')).toHaveCount(2)
  const paused = page.getByRole('article', { name:'Task qa-orders' })
  await expect(paused).toContainText('Schedule paused')
  await page.getByLabel('Search tasks').fill('Quality')
  await expect(page.getByRole('article')).toHaveCount(1)
  await expect(paused).toBeVisible()
  await page.getByLabel('Search tasks').fill('main')
  await expect(page.getByRole('article', { name:'Task dev-orders' })).toBeVisible()
  await page.getByLabel('Search tasks').fill('missing')
  await expect(page.getByText('No tasks match your search.')).toBeVisible()
  await page.getByLabel('Search tasks').fill('')
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Run history' }).click()
  await expect(page.getByText('Waiting to retry', { exact:true })).toBeVisible()
  await page.screenshot({ path:testInfo.outputPath('git-sync-desktop.png'), fullPage:true })
  await page.setViewportSize({ width:390, height:844 })
  await expect(paused).toBeVisible()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('git-sync-mobile.png'), fullPage:true })
  await page.getByRole('button', { name:'New task', exact:true }).click()
  await expect(page.getByLabel('Task alias', { exact:true })).toBeFocused()
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('git-sync-form-mobile.png'), fullPage:true })
})

test('tiles sort by displayed name with case and numeric ordering after refresh and rename', async ({ page }) => {
  const state = await setup(page, [
    { ...task, id:'z', alias:'Zeta' }, { ...task, id:'10', alias:'alpha10' },
    { ...task, id:'2', alias:'Alpha2' }, { ...task, id:'fallback', alias:'' }
  ])
  const names = page.getByRole('article').getByRole('heading', { level:3 })
  await expect(names).toHaveText(['Alpha2', 'alpha10', 'Development', 'Zeta'])
  state.tasks.reverse()
  await page.getByRole('button', { name:'Refresh tasks', exact:true }).click()
  await expect(names).toHaveText(['Alpha2', 'alpha10', 'Development', 'Zeta'])
  await page.getByRole('article', { name:'Task Zeta', exact:true }).getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByLabel('Task alias', { exact:true }).fill('Aardvark')
  await page.getByRole('button', { name:'Save changes', exact:true }).click()
  await expect(names).toHaveText(['Aardvark', 'Alpha2', 'alpha10', 'Development'])
})

test('task selection preserves filtered tasks and refresh removes missing selections', async ({ page }) => {
  const state = await setup(page)
  const bulk = page.getByRole('region', { name:'Bulk Git Sync settings' })
  await page.getByLabel('Select dev-orders', { exact:true }).check()
  await page.getByLabel('Search tasks').fill('Quality')
  await expect(bulk).toContainText('1 hidden by filter')
  await page.getByRole('button', { name:'Select visible tasks', exact:true }).click()
  await expect(bulk).toContainText('2 tasks selected')
  await page.getByRole('button', { name:'Deselect visible tasks', exact:true }).click()
  await expect(bulk).toContainText('1 task selected')
  await expect(bulk).toContainText('1 hidden by filter')
  await page.getByLabel('Search tasks').fill('')
  await expect(page.getByLabel('Select dev-orders', { exact:true })).toBeChecked()
  await expect(page.getByLabel('Select qa-orders', { exact:true })).not.toBeChecked()
  await page.getByRole('button', { name:'Select visible tasks', exact:true }).click()
  state.tasks = [pausedTask]
  await page.getByRole('button', { name:'Refresh tasks', exact:true }).click()
  await expect(bulk).toContainText('1 task selected')
  await bulk.getByRole('button', { name:'Clear selection' }).click()
  await expect(bulk).toHaveCount(0)
})

test('bulk editing applies only checked settings to selected tasks including hidden selections', async ({ page }, testInfo) => {
  const third = { ...task, id:'sync-third', alias:'unselected', pollIntervalMinutes:90 }
  const state = await setup(page, [task, pausedTask, third])
  await page.getByLabel('Select dev-orders', { exact:true }).check()
  await page.getByLabel('Select qa-orders', { exact:true }).check()
  await page.getByLabel('Search tasks').fill('Quality')
  const bulk = page.getByRole('region', { name:'Bulk Git Sync settings' })
  await expect(bulk).toContainText('1 hidden by filter')
  await bulk.getByRole('button', { name:'Edit selected settings' }).click()
  const save = bulk.getByRole('button', { name:'Save selected settings' })
  await expect(save).toBeDisabled()
  await expect(bulk.getByLabel('Capture interval (minutes)', { exact:true })).toBeDisabled()
  await bulk.getByLabel('Set capture interval', { exact:true }).check()
  await bulk.getByLabel('Capture interval (minutes)', { exact:true }).fill('14')
  await expect(save).toBeDisabled()
  await bulk.getByLabel('Capture interval (minutes)', { exact:true }).fill('30')
  await save.click()
  await expect(page.getByRole('status')).toHaveText('Settings updated for 2 tasks.')
  expect(state.writes[0]).toEqual({ method:'PUT', path:'/api/schema-polling/tasks/bulk', body:{ taskIds:['sync-dev', 'sync-qa'], pollIntervalMinutes:30 } })
  expect(state.tasks.map(t => t.pollIntervalMinutes)).toEqual([30, 30, 90])
  expect(state.tasks.map(t => t.enabled)).toEqual([true, false, true])
  expect(state.tasks.map(t => t.options)).toEqual([pollingOptions, pollingOptions, pollingOptions])
  await expect(bulk.getByRole('button', { name:'Edit selected settings' })).toHaveAttribute('aria-expanded', 'false')

  await bulk.getByRole('button', { name:'Edit selected settings' }).click()
  await bulk.getByLabel('Set included object types', { exact:true }).check()
  await bulk.getByLabel('Include all object types', { exact:true }).uncheck()
  await expect(save).toBeDisabled()
  await expect(bulk.getByRole('alert')).toHaveText('Choose at least one schema object type.')
  await bulk.getByLabel('Include Tables', { exact:true }).check()
  await bulk.getByLabel('Set comparison ignore rules', { exact:true }).check()
  await bulk.getByLabel('Ignore SQL comments', { exact:true }).check()
  await bulk.getByLabel('Set DEFAULT constraint name handling', { exact:true }).check()
  await bulk.getByLabel('Omit DEFAULT constraint names', { exact:true }).uncheck()
  await bulk.getByLabel('Set automatic capture schedule', { exact:true }).check()
  await bulk.getByLabel('Schedule automatic captures', { exact:true }).uncheck()
  await page.screenshot({ path:testInfo.outputPath('git-sync-bulk-desktop.png'), fullPage:true })
  await page.setViewportSize({ width:390, height:844 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('git-sync-bulk-mobile.png'), fullPage:true })
  await save.click()
  await expect(bulk.getByRole('button', { name:'Edit selected settings' })).toHaveAttribute('aria-expanded', 'false')
  expect(state.writes[1].body).toEqual({ taskIds:['sync-dev', 'sync-qa'], enabled:false, objectTypes:['Table'], comparison:{ ...pollingOptions.comparison, ignoreComments:true }, ignoreDefaultConstraintNames:false })
  await page.getByLabel('Search tasks').fill('')
  await expect(page.getByRole('article', { name:'Task dev-orders' })).toContainText('Schedule paused')
  await expect(page.getByRole('article', { name:'Task unselected' })).toContainText('Every 90 minutes')
})

test('bulk save failures retain selection and values for retry and preset copies only checked groups', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('button', { name:'Select visible tasks', exact:true }).click()
  const bulk = page.getByRole('region', { name:'Bulk Git Sync settings' })
  await bulk.getByRole('button', { name:'Edit selected settings' }).click()
  await bulk.getByLabel('Set included object types', { exact:true }).check()
  await bulk.getByRole('button', { name:'Use Schema Compare settings', exact:true }).click()
  await expect(bulk.getByLabel('Include Triggers', { exact:true })).not.toBeChecked()
  await expect(bulk.getByLabel('Ignore COLLATE clauses')).toBeChecked()
  await page.route('**/api/schema-polling/tasks/bulk', route => route.fulfill({ status:409, json:{ message:'Could not update the selected tasks.' } }))
  await bulk.getByRole('button', { name:'Save selected settings' }).click()
  await expect(page.getByRole('alert')).toContainText('Could not update the selected tasks.')
  await expect(bulk).toContainText('2 tasks selected')
  await expect(bulk.getByLabel('Set included object types', { exact:true })).toBeChecked()
  await expect(bulk.getByRole('button', { name:'Save selected settings' })).toBeEnabled()
  await page.unroute('**/api/schema-polling/tasks/bulk')
  await bulk.getByRole('button', { name:'Save selected settings' }).click()
  await expect(page.getByRole('status')).toHaveText('Settings updated for 2 tasks.')
  expect(state.writes[0].body).toEqual({ taskIds:['sync-dev', 'sync-qa'], objectTypes:DEFAULT_SQL_PREFERENCES.schemaCompare.includedObjectTypes })
})

test('creation validates required fields, intervals and HTTPS URLs before saving', async ({ page }) => {
  const state = await setup(page, [])
  await expect(page.getByText('Start tracking schema changes')).toBeVisible()
  await page.getByRole('button', { name:'New task', exact:true }).click()
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  expect(state.writes).toHaveLength(0)
  await page.getByLabel('Connection', { exact:true }).selectOption('dev')
  await page.getByLabel('Task alias', { exact:true }).fill('dev orders')
  await page.getByLabel('Repository URL', { exact:true }).fill(repositoryUrl)
  await page.getByLabel('Personal access token', { exact:true }).fill('test-token')
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  expect(state.writes).toHaveLength(0)
  await expect(page.getByLabel('Task alias', { exact:true })).toBeFocused()
  await page.getByLabel('Task alias', { exact:true }).fill('dev-orders')
  await page.getByLabel('Capture interval (minutes)', { exact:true }).fill('14')
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  expect(state.writes).toHaveLength(0)
  await page.getByLabel('Capture interval (minutes)', { exact:true }).fill('30')
  await page.getByLabel('Repository URL', { exact:true }).fill('http://example.com/repo')
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  await expect(page.getByRole('alert')).toContainText('HTTPS repository URL')
  expect(state.writes).toHaveLength(0)
  await page.getByLabel('Repository URL', { exact:true }).fill('https://user:password@example.com/repo')
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  expect(state.writes).toHaveLength(0)
  // Azure DevOps clone URLs containing only an organization username remain supported.
  await page.getByLabel('Repository URL', { exact:true }).fill(repositoryUrl.replace('https://', 'https://example@'))
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('Task created.')
  expect(state.writes[0].body).toMatchObject({ alias:'dev-orders', targetId:'dev', personalAccessToken:'test-token', pollIntervalMinutes:30 })
  await expect(page.getByRole('form')).toHaveCount(0)
  await page.getByRole('article').getByRole('button', { name:'Edit', exact:true }).click()
  await expect(page.getByLabel('Personal access token', { exact:true })).toHaveValue('')
})

test('new task discovery exposes all branches and saves the dropdown selection', async ({ page }) => {
  const state = await setup(page, [])
  await page.getByRole('button', { name:'New task', exact:true }).click()
  await page.getByLabel('Connection', { exact:true }).selectOption('dev')
  await page.getByLabel('Task alias', { exact:true }).fill('new-sync')
  await page.getByLabel('Repository URL', { exact:true }).fill(repositoryUrl)
  await page.getByLabel('Personal access token', { exact:true }).fill('test-token')
  await page.getByRole('button', { name:'Discover branches', exact:true }).click()
  const branch = page.getByRole('combobox', { name:'Branch', exact:true })
  await expect(branch).toHaveValue('main')
  await expect(branch.locator('option')).toHaveText(['main', 'schema-history'])
  await branch.focus()
  await branch.press('ArrowDown')
  await branch.press('Enter')
  await expect(branch).toHaveValue('schema-history')
  await page.getByRole('button', { name:'Create task', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('Task created.')
  expect(state.writes[1].body).toMatchObject({ branch:'schema-history', personalAccessToken:'test-token' })
})

test('SQL export defaults and comparison options persist when editing a task', async ({ page }, testInfo) => {
  const state = await setup(page)
  const edit = () => page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Edit', exact:true }).click()
  await edit()
  await page.getByText('SQL export and comparison options', { exact:true }).click()
  await expect(page.getByLabel('Ignore COLLATE clauses')).toBeChecked()
  await expect(page.getByLabel('Omit DEFAULT constraint names')).toBeChecked()
  await expect(page.getByLabel('Include all object types')).toBeChecked()
  await page.getByLabel('Ignore formatting whitespace').check()
  await page.getByLabel('Ignore SQL comments').check()
  await page.getByLabel('Ignore identity seed values').check()
  await page.getByLabel('Include Triggers', { exact:true }).uncheck()
  await page.setViewportSize({ width:390, height:844 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await page.screenshot({ path:testInfo.outputPath('git-sync-options-mobile.png'), fullPage:true })
  await page.getByRole('button', { name:'Save changes', exact:true }).click()
  await expect(page.getByRole('status')).toHaveText('Task updated.')
  expect(state.writes[0].body.options.comparison).toMatchObject({ ignoreColumnCollation:true, ignoreWhitespace:true, ignoreComments:true, ignoreIdentitySeed:true })
  expect(state.writes[0].body.options.objectTypes).not.toContain('Trigger')
  await edit()
  await page.getByText('SQL export and comparison options', { exact:true }).click()
  await expect(page.getByLabel('Ignore formatting whitespace')).toBeChecked()
  await expect(page.getByLabel('Include Triggers', { exact:true })).not.toBeChecked()
  await page.getByLabel('Ignore COLLATE clauses').uncheck()
  await page.getByLabel('Omit DEFAULT constraint names').uncheck()
  await page.getByRole('button', { name:'Save changes', exact:true }).click()
  await expect(page.getByRole('status')).toHaveText('Task updated.')
  expect(state.writes[1].body.options).toMatchObject({ comparison:{ ignoreColumnCollation:false }, ignoreDefaultConstraintNames:false })
})

test('task can copy the user comparison profile without changing its export-name choice', async ({ page }) => {
  const state = await setup(page)
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByText('SQL export and comparison options', { exact:true }).click()
  await page.getByRole('button', { name:'Use Schema Compare settings', exact:true }).click()
  await expect(page.getByLabel('Include Triggers', { exact:true })).not.toBeChecked()
  await expect(page.getByLabel('Ignore COLLATE clauses')).not.toBeChecked()
  await expect(page.getByLabel('Omit DEFAULT constraint names')).toBeChecked()
  await page.getByRole('button', { name:'Save changes', exact:true }).click()
  await expect(page.getByRole('status')).toHaveText('Task updated.')
  expect(state.writes[0].body.options.objectTypes).toEqual(['Table', 'View', 'StoredProcedure', 'Function', 'Synonym', 'UserDefinedType'])
})

test('discovery preserves a manual branch and allows switching between entry and selection', async ({ page }) => {
  await setup(page)
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByLabel('Branch', { exact:true }).fill('custom-branch')
  await page.getByRole('button', { name:'Discover branches', exact:true }).click()
  const branch = page.getByRole('combobox', { name:'Branch', exact:true })
  await expect(branch).toHaveValue('custom-branch')
  await expect(branch.locator('option')).toHaveText(['custom-branch (current branch)', 'main', 'schema-history'])
  await branch.selectOption('schema-history')
  await page.getByRole('button', { name:'Enter branch manually', exact:true }).click()
  await expect(page.getByRole('textbox', { name:'Branch', exact:true })).toHaveValue('schema-history')
  await page.getByRole('textbox', { name:'Branch', exact:true }).fill('another-branch')
  await page.getByRole('button', { name:'Choose discovered branch', exact:true }).click()
  await expect(branch).toHaveValue('another-branch')
  await branch.selectOption('main')
  await page.getByLabel('Repository URL', { exact:true }).fill('https://example.com/new-repo')
  await expect(branch).toHaveCount(0)
  await expect(page.getByRole('textbox', { name:'Branch', exact:true })).toHaveValue('main')
  await expect(page.getByRole('button', { name:'Enter branch manually', exact:true })).toHaveCount(0)
})

test('editing and branch discovery reuse the saved token, and pausing hides the next capture', async ({ page }) => {
  const state = await setup(page)
  const card = page.getByRole('article', { name:'Task dev-orders' })
  await card.getByRole('button', { name:'Edit', exact:true }).click()
  await expect(page.getByLabel('Connection', { exact:true })).toBeDisabled()
  await expect(page.getByLabel('Personal access token', { exact:true })).toHaveAttribute('type', 'password')
  await page.getByRole('button', { name:'Discover branches', exact:true }).click()
  await expect(page.getByText(/2 branches found/)).toBeVisible()
  expect(state.writes[0]).toEqual({ method:'POST', path:'/api/schema-polling/tasks/sync-dev/discover-branches', body:{ repositoryUrl } })
  await page.getByRole('combobox', { name:'Branch', exact:true }).selectOption('schema-history')
  await page.getByLabel('Schedule automatic captures').uncheck()
  await page.getByRole('button', { name:'Save changes', exact:true }).click()
  await expect(page.getByRole('status')).toHaveText('Task updated.')
  expect(state.writes[1].body.personalAccessToken).toBe('')
  expect(state.writes[1].body.branch).toBe('schema-history')
  await expect(card).toContainText('Schedule paused')
  await expect(card.getByRole('button', { name:'Run now', exact:true })).toBeEnabled()
})

test('run now opens live history and shows publication, counts and retry details', async ({ page }) => {
  const state = await setup(page)
  await page.clock.install()
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Run now', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('Run queued for “dev-orders”')
  await expect(page.getByText('Waiting to retry', { exact:true })).toBeVisible()
  await expect(page.getByText(/Next retry:/)).toContainText('2 attempts')
  await page.getByText('Retry reason', { exact:true }).click()
  await expect(page.getByText('Remote temporarily unavailable.')).toBeVisible()
  state.runs = [{ ...pendingRun, status:'Published', commitHash:'0123456789abcdef', finishedAtUtc:'2026-10-06T12:05:00Z', addedCount:1, changedCount:2, removedCount:3, error:null }]
  await page.clock.fastForward(5000)
  await expect(page.getByText('Published', { exact:true })).toBeVisible()
  await expect(page.getByText('0123456789', { exact:true })).toBeVisible()
  await expect(page.getByText('1 added', { exact:true })).toBeVisible()
  await expect(page.getByText('2 changed', { exact:true })).toBeVisible()
  await expect(page.getByText('3 removed', { exact:true })).toBeVisible()
  expect(state.runReads).toBe(2)
  await page.getByRole('button', { name:'Close history' }).click()
  await page.clock.fastForward(10000)
  expect(state.runReads).toBe(2)
})

test('failed actions retain input and tasks, and deletion requires confirmation', async ({ page }) => {
  const state = await setup(page)
  const card = page.getByRole('article', { name:'Task dev-orders' })
  await page.route('**/api/schema-polling/tasks/sync-dev', route => route.fulfill({ status:409, json:{ message:'The task has an active run.' } }))
  await card.getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByLabel('Task alias', { exact:true }).fill('renamed')
  await page.getByRole('button', { name:'Save changes', exact:true }).click()
  await expect(page.getByRole('alert')).toHaveText('The task has an active run.')
  await expect(page.getByLabel('Task alias', { exact:true })).toHaveValue('renamed')
  await page.getByRole('button', { name:'Cancel', exact:true }).click()
  await card.getByRole('button', { name:'Delete', exact:true }).click()
  await card.getByRole('button', { name:'Cancel delete', exact:true }).click()
  expect(state.writes).toHaveLength(0)
  await card.getByRole('button', { name:'Delete', exact:true }).click()
  await card.getByRole('button', { name:'Confirm delete', exact:true }).click()
  await expect(page.getByRole('alert')).toHaveText('The task has an active run.')
  await expect(card).toBeVisible()
  await page.unroute('**/api/schema-polling/tasks/sync-dev')
  await card.getByRole('button', { name:'Confirm delete', exact:true }).click()
  await expect(page.getByRole('status')).toContainText('deleted')
  await expect(card).toHaveCount(0)
  expect(state.writes[0].method).toBe('DELETE')
})

test('listing and history failures have retry controls and never appear as empty results', async ({ page }) => {
  await setup(page)
  await page.route('**/api/schema-polling/tasks', route => route.fulfill({ status:503, json:{ message:'Tasks unavailable right now.' } }))
  await page.getByRole('button', { name:'Refresh tasks', exact:true }).click()
  await expect(page.getByRole('alert')).toContainText('Tasks unavailable right now.')
  await expect(page.getByRole('article')).toHaveCount(2)
  await page.unroute('**/api/schema-polling/tasks')
  await page.getByRole('button', { name:'Refresh tasks', exact:true }).click()
  await expect(page.getByRole('alert')).toHaveCount(0)
  await page.route('**/api/schema-polling/tasks/sync-dev/runs?*', route => route.fulfill({ status:503, json:{ message:'History unavailable right now.' } }))
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Run history' }).click()
  await expect(page.getByRole('alert')).toContainText('History unavailable right now.')
  await expect(page.getByText(/No runs yet/)).toHaveCount(0)
  await page.unroute('**/api/schema-polling/tasks/sync-dev/runs?*')
  await page.getByRole('button', { name:'Refresh history', exact:true }).click()
  await expect(page.getByText('Waiting to retry', { exact:true })).toBeVisible()
  await expect(page.getByRole('alert')).toHaveCount(0)
})

test('late branch responses are discarded after repository changes', async ({ page }) => {
  await setup(page)
  let release!: () => void
  const gate = new Promise<void>(resolve => { release = resolve })
  let requested = false
  await page.route('**/api/schema-polling/tasks/sync-dev/discover-branches', async route => {
    requested = true
    await gate
    await route.fulfill({ json:{ branches:['old-repository-branch'] } })
  })
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Edit', exact:true }).click()
  await page.getByRole('button', { name:'Discover branches', exact:true }).click()
  await expect.poll(() => requested).toBe(true)
  await page.getByLabel('Repository URL', { exact:true }).fill('https://example.com/new-repo')
  await page.route('**/api/schema-polling/tasks/sync-dev/discover-branches', route => route.fulfill({ json:{ branches:['new-repository-branch'] } }))
  await page.getByRole('button', { name:'Discover branches', exact:true }).click()
  const branch = page.getByRole('combobox', { name:'Branch', exact:true })
  await expect(branch.locator('option')).toHaveText(['main (current branch)', 'new-repository-branch'])
  const oldResponse = page.waitForResponse(response => response.url().endsWith('/sync-dev/discover-branches'))
  release()
  await oldResponse
  await expect(branch.locator('option')).toHaveText(['main (current branch)', 'new-repository-branch'])
})

test('switching history tasks ignores a late response from the previous task', async ({ page }) => {
  await setup(page)
  let release!: () => void
  const gate = new Promise<void>(resolve => { release = resolve })
  let requested = false
  await page.route('**/api/schema-polling/tasks/sync-dev/runs?*', async route => {
    requested = true
    await gate
    await route.fulfill({ json:[pendingRun] })
  })
  await page.getByRole('article', { name:'Task dev-orders' }).getByRole('button', { name:'Run history' }).click()
  await expect.poll(() => requested).toBe(true)
  await page.getByRole('article', { name:'Task qa-orders' }).getByRole('button', { name:'Run history' }).click()
  await expect(page.getByRole('region', { name:'Run history for qa-orders', exact:true })).toContainText('No runs yet.')
  const oldResponse = page.waitForResponse(response => response.url().includes('/sync-dev/runs'))
  release()
  await oldResponse
  await expect(page.getByText('Waiting to retry', { exact:true })).toHaveCount(0)
  await expect(page.getByRole('region', { name:'Run history for qa-orders', exact:true })).toContainText('No runs yet.')
})
