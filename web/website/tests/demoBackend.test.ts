import assert from 'node:assert/strict'
import { readdirSync, readFileSync } from 'node:fs'
import { test } from 'node:test'
import type * as api from '../../src/api'
import { createBackend, routes, workspaces } from '../demo/backend/server'

type Status = { status:number }
const settled = () => new Promise(resolve => { setImmediate(resolve) })

/** A demo whose waits take no time, with the calls the app makes. */
function demo(workspaceId:string = workspaces[0].id) {
  const backend = createBackend({ startPage:'query', wait:settled as () => Promise<void> })
  async function request<T>(method:string, path:string, body?:unknown):Promise<T & Status> {
    const response = await backend.fetch(path, { method, headers:{ 'Content-Type':'application/json', 'X-SqlDeploy-Workspace':workspaceId }, body:body === undefined ? undefined : body instanceof FormData ? body : JSON.stringify(body) })
    const text = await response.text()
    const value = text && response.headers.get('Content-Type')?.includes('json') ? JSON.parse(text) : { text }
    return Object.assign(value, { status:response.status })
  }
  const get = <T>(path:string) => request<T>('GET', path)
  const post = <T>(path:string, body?:unknown) => request<T>('POST', path, body)
  const targets = async () => Object.fromEntries((await get<api.Target[]>('/api/targets')).map(target => [target.name, target.id])) as Record<string, string>
  async function finished(id:string) {
    for (let turn = 0; turn < 2000; turn++) {
      // The JSON status of the deployment hides the HTTP status here, which is what these tests compare.
      const detail = await (await backend.fetch(`/api/deployments/${id}`, { headers:{ 'X-SqlDeploy-Workspace':workspaceId } })).json() as api.DeploymentDetail
      if (!['PendingApproval', 'Scheduled', 'Queued', 'Running'].includes(detail.status)) return detail
      await settled()
    }
    throw new Error(`Deployment ${id} did not finish.`)
  }
  async function deploy(body:object) {
    const response = await backend.fetch('/api/deployments', { method:'POST', headers:{ 'X-SqlDeploy-Workspace':workspaceId }, body:JSON.stringify(body) })
    const { deploymentId } = await response.json() as { deploymentId:string }
    assert.equal(response.status, 200)
    return deploymentId
  }
  const approve = async (id:string) => { assert.equal((await backend.fetch(`/api/deployments/${id}/approve`, { method:'POST', headers:{ 'X-SqlDeploy-Workspace':workspaceId } })).status, 200); return finished(id) }
  return { backend, request, get, post, targets, finished, deploy, approve }
}
const compareOptions = { ignoreWhitespace:true, ignoreCase:false, ignoreComments:false, matchSourceColumnOrder:false }

test('every demo endpoint has the method and path of a real API endpoint', () => {
  const folder = new URL('../../../api/', import.meta.url)
  const real = new Set<string>()
  const shape = (method:string, path:string) => `${method.toUpperCase()} /${path.replace(/^\/|\/$/g, '').replace(/\{[^}]+\}/g, '{}').toLowerCase()}`
  for (const file of readdirSync(new URL('Controllers/', folder)).filter(name => name.endsWith('.cs'))) {
    const source = readFileSync(new URL(`Controllers/${file}`, folder), 'utf8')
    for (const part of source.split(/(?=\bclass \w+Controller\b)/).slice(1)) {
      const name = /class (\w+)Controller/.exec(part)![1]
      const before = source.slice(0, source.indexOf(part))
      const base = ([...before.matchAll(/\bRoute\("([^"]*)"\)/g)].at(-1)?.[1] ?? '').replace('[controller]', name)
      for (const [, method, template = ''] of part.matchAll(/[[,]\s*Http(Get|Post|Put|Delete)(?:\("([^"]*)"[^)]*\))?/g)) real.add(shape(method, /^[/~]/.test(template) ? template.replace('~', '') : `${base}/${template}`))
    }
  }
  for (const [, method, path] of readFileSync(new URL('Program.cs', folder), 'utf8').matchAll(/Map(Get|Post|Put|Delete)\("([^"]+)"/g)) real.add(shape(method, path))
  assert.ok(real.size > 100, `Only ${real.size} real endpoints were found.`)
  assert.deepEqual(routes.map(([method, path]) => shape(method, path)).filter(route => !real.has(route)), [])
})

for (const { id, engine } of workspaces) test(`${engine}: a schema difference becomes a migration, is approved and reaches the fleet`, async () => {
  const { get, post, targets, deploy, approve, finished } = demo(id)
  const { Development, Testing } = await targets()
  const sides = { source:{ targetId:Development }, destination:{ targetId:Testing }, options:compareOptions }

  // Migration 003 is waiting for approval, and the view exists only on Development.
  const differences = async () => (await post<api.SchemaCompareResult>('/api/schema-compare', sides)).objects.filter(item => item.status !== 'Identical').map(item => `${item.name} ${item.status}`)
  assert.deepEqual(await differences(), ['inventory Different', 'stock_by_warehouse SourceOnly'])
  const [pending] = await get<api.DeploymentSummary[]>('/api/deployments')
  assert.equal(pending.status, 'PendingApproval')
  assert.equal((await approve(pending.id)).status, 'Succeeded')
  assert.deepEqual(await differences(), ['stock_by_warehouse SourceOnly'])

  const view = (await post<api.SchemaCompareResult>('/api/schema-compare', sides)).objects.find(item => item.status === 'SourceOnly')!
  const draft = await post<api.SchemaMigrationDraft>('/api/schema-compare/migration', { ...sides, objectKeys:[view.key], includeDrops:false, version:'004', name:'Stock by warehouse' })
  assert.equal(draft.fileName, '004_stock_by_warehouse.sql')
  assert.equal((await post('/api/migrations', { fileName:draft.fileName, content:draft.content })).status, 200)
  assert.equal((await post('/api/migrations', { fileName:draft.fileName, content:draft.content })).status, 409)

  const compiled = await finished(await deploy({ mode:'DryRunCompile', targetIds:[Testing], versions:['004'] }))
  assert.equal(compiled.status, 'Succeeded')
  assert.deepEqual(await differences(), ['stock_by_warehouse SourceOnly'], 'a dry run changes nothing')

  const request = await deploy({ mode:'Apply', targetIds:[Testing], versions:['004'] })
  const preview = await get<api.DeploymentApprovalPreview>(`/api/deployments/${request}/preview`)
  assert.deepEqual(preview.migrations.map(item => `${item.version} ${item.direction}`), ['004 Up'])
  assert.match(preview.migrations[0].sql, /CREATE VIEW/)
  assert.equal((await approve(request)).status, 'Succeeded')
  assert.deepEqual(await differences(), [])

  const fleet = await post<api.MigrationStatusReport>('/api/fleet/status', { targetIds:[Testing] })
  assert.deepEqual(Object.values(fleet.targets[0].cells).map(cell => cell.state), ['Applied', 'Applied', 'Applied', 'Applied'])

  const undone = await approve(await deploy({ mode:'Rollback', targetIds:[Testing], versions:[], toVersion:'002' }))
  assert.equal(undone.status, 'Succeeded')
  assert.deepEqual((await get<{ steps:{ version:string, direction:string, state:string }[] }>(`/api/deployments/${undone.id}/steps`)).steps.map(step => `${step.version} ${step.direction} ${step.state}`), ['004 Down Committed', '003 Down Committed'])
  assert.deepEqual(await differences(), ['inventory Different', 'stock_by_warehouse SourceOnly'])
})

for (const { id, engine } of workspaces) test(`${engine}: saved queries, the explorer and compare mode answer like the server`, async () => {
  const { backend, get, post, targets } = demo(id)
  const { Development, Testing } = await targets()
  const saved = await get<api.QueryAsset[]>('/api/account/queries')
  assert.equal(saved.length, 3)
  for (const { name, sql } of saved) {
    const [result] = await post<api.QueryTargetResult[]>('/api/queries', { targetIds:[Development], sql })
    assert.ok(!result.error && result.result!.rowCount, `${name}: ${result.error}`)
  }
  const response = await backend.fetch('/api/queries', { method:'POST', headers:{ Accept:'application/x-ndjson', 'X-SqlDeploy-Workspace':id }, body:JSON.stringify({ targetIds:[Development, Testing], sql:saved[0].sql, compare:true }) })
  const events = (await response.text()).trim().split('\n').map(line => JSON.parse(line))
  assert.deepEqual(events.map(event => event.type), ['batch', 'target', 'batch', 'target', 'complete'])
  assert.equal((await post('/api/queries', { targetIds:[Development, Testing], sql:'DELETE FROM inventory', compare:true })).status, 400)
  assert.equal((await post('/api/queries', { targetIds:[], sql:'SELECT 1' })).status, 400)

  const catalog = await get<api.DatabaseCatalog>(`/api/explorer/targets/${Development}/catalog`)
  assert.deepEqual(catalog.tables.map(table => table.name).sort(), ['inventory', 'stock_movements', 'warehouses'])
  for (const { schema, name } of [...catalog.tables, ...catalog.views]) {
    const detail = await get<api.DatabaseObjectDetail>(`/api/explorer/targets/${Development}/objects/${schema}/${name}`)
    assert.ok(detail.columns.length, name)
    assert.match((await get<{ script:string }>(`/api/explorer/targets/${Development}/objects/${schema}/${name}/script?action=create`)).script, /^CREATE (TABLE|VIEW)/)
  }
  assert.equal((await get<api.DatabaseRelationship[]>(`/api/explorer/targets/${Development}/relationships`)).length, 2)
})

test('query parameters are bound as values and quoted identifiers', async () => {
  const { post, targets } = demo()
  const { Development } = await targets()
  const parameterDefinitions = [{ name:'limit', type:'Int', required:true, identifier:false }, { name:'table', type:'NVarChar', required:true, identifier:true }]
  const run = (parameters:Record<string, string>) => post<api.QueryTargetResult[]>('/api/queries', { targetIds:[Development], sql:'SELECT item FROM {{table}} WHERE quantity <= @limit', parameterDefinitions, parameters })
  assert.deepEqual((await run({ limit:'2', table:'inventory' }))[0].result!.rows, [['Staplers']])
  assert.equal((await run({ limit:'two', table:'inventory' })).status, 400)
  assert.equal((await run({ limit:'2', table:'inventory; DROP TABLE inventory' })).status, 400)
  assert.equal((await run({ table:'inventory' })).status, 400)
})

test('a failing migration leaves its own database unchanged and reports what was committed', async () => {
  const { get, post, targets, deploy, approve } = demo()
  const { Development, Production } = await targets()
  await post('/api/migrations', { fileName:'004_backup.sql', content:'-- +migrate Up\nCREATE TABLE dbo.inventory_backup (id int NOT NULL);\n-- +migrate Down\nDROP TABLE dbo.inventory_backup;' })
  // Production already has a table with this name.
  const detail = await approve(await deploy({ mode:'Apply', targetIds:[Development, Production], versions:['004'] }))
  assert.equal(detail.status, 'PartiallyApplied')
  assert.deepEqual(detail.targets.map(target => `${target.targetName} ${target.status}`), ['Development PartiallyApplied', 'Production Failed'])
  const fleet = await post<api.MigrationStatusReport>('/api/fleet/status', {})
  assert.deepEqual(fleet.targets.filter(target => target.cells['004'].state === 'Applied').map(target => target.targetName), ['Development'])
  const { entries } = await get<{ entries:{ level:string }[] }>(`/api/deployments/${detail.id}/log-replay?after=0&limit=500`)
  assert.deepEqual([...new Set(entries.map(entry => entry.level))].sort(), ['error', 'info', 'sql', 'success', 'warn'])
})

test('approval, schedule and cancellation rules match the server', async () => {
  const { get, post, targets, deploy, approve } = demo()
  const { Testing } = await targets()
  const [pending] = await get<api.DeploymentSummary[]>('/api/deployments')
  const call = (action:string, body = {}) => post<{ message:string }>(`/api/deployments/${pending.id}/${action}`, body)
  await call('reject', { reason:'Wait for the release window' })
  const rejected = await get<api.DeploymentDetail>(`/api/deployments/${pending.id}`)
  assert.equal(rejected.rejectionReason, 'Wait for the release window')
  assert.equal((await get(`/api/deployments/${pending.id}/preview`)).status, 409)
  assert.match((await call('approve')).message, /'Rejected', not pending approval/)

  const apply = { mode:'Apply', targetIds:[Testing], versions:['003'] }
  assert.match((await post<{ message:string }>('/api/deployments', { ...apply, mode:'DryRunCompile', scheduledForUtc:new Date(Date.now() + 60_000).toISOString() })).message, /dry runs start immediately/)
  assert.match((await post<{ message:string }>('/api/deployments', { ...apply, scheduledForUtc:'2020-01-01T00:00:00Z' })).message, /in the past/)
  assert.match((await post<{ message:string }>('/api/deployments', { ...apply, targetIds:[] })).message, /at least one connection/)

  // A plan is only good for the history that it was made from.
  const [first, second] = [await deploy(apply), await deploy(apply)]
  assert.equal((await approve(first)).status, 'Succeeded')
  const stale = await approve(second)
  assert.equal(stale.status, 'Failed')
  assert.match(stale.targets[0].message!, /changed after planning/)
})

test('snapshots, drift and scratch verification work on the sample data', async () => {
  const { get, post, request, targets } = demo()
  const { Production, Scratch, Testing } = await targets()
  const [baseline] = await get<api.SchemaSnapshotSummary[]>('/api/schema-snapshots')
  const drift = await post<api.SchemaDriftReport>('/api/fleet/drift', { snapshotId:baseline.id, options:compareOptions })
  assert.deepEqual(drift.targets.map(target => `${target.targetName} ${target.inSync}`), ['Development false', 'Production false', 'Scratch true', 'Testing true'])
  assert.deepEqual(drift.targets.find(target => target.targetId === Production)!.objects.map(item => `${item.key} ${item.status}`), ['Table|dbo|inventory_backup Extra'])

  const before = await get<api.DatabaseCatalog>(`/api/explorer/targets/${Scratch}/catalog`)
  const verified = await post<api.MigrationVerification>('/api/fleet/verify', { scratchTargetId:Scratch, versions:['003'] })
  assert.ok(verified.passed, JSON.stringify(verified.steps))
  assert.equal(verified.upChangedObjects, 1)
  assert.deepEqual((await get<api.DatabaseCatalog>(`/api/explorer/targets/${Scratch}/catalog`)).tables, before.tables)
  assert.equal((await post('/api/fleet/verify', { scratchTargetId:Testing, versions:['003'] })).status, 400)

  const saved = await post<api.SchemaSnapshotSummary>('/api/schema-snapshots', { targetId:Production, environment:'Before cleanup', objectTypes:['Table'] })
  assert.equal(saved.objectCount, 4)
  assert.equal((await request('DELETE', `/api/schema-snapshots/${saved.id}`)).status, 204)
  assert.equal((await get<api.SchemaSnapshotSummary[]>('/api/schema-snapshots')).length, 1)
})

test('workspaces are separate, and anything else is refused with an explanation', async () => {
  const { backend, get } = demo()
  const elsewhere = await backend.fetch('/api/targets', { headers:{ 'X-SqlDeploy-Workspace':'project:other' } })
  assert.equal(elsewhere.status, 403)
  const missing = await get<{ message:string }>('/api/backups')
  assert.equal(missing.status, 501)
  assert.match(missing.message, /not part of the browser demo/)
  for (const { id, engine } of workspaces) {
    const listed = await (await backend.fetch('/api/targets', { headers:{ 'X-SqlDeploy-Workspace':id } })).json() as api.Target[]
    assert.ok(listed.every(target => target.engine === engine && target.connectionContext!.server.endsWith('.demo.invalid')))
  }
})
