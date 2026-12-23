import type * as api from '../../../src/api'
import type { DatabaseEngine } from '../../../src/connections'
import { quoteIdentifier } from '../../../src/sql/completion'
import { schemaTypesFor } from '../../../src/schemaObjectTypes'
import { cloneDatabase, findTable, findView, runMigration, runScript } from './database'
import type { Parameters } from './database'
import { contextOf, Deployments } from './deployments'
import { LogHub } from './logHub'
import { adapt, lint, loadMigrations, sha256, transactionProblem, versionOf } from './migrations'
import { visitor } from './sampleData'
import { ApiError, createSandbox } from './sandbox'
import type { Connection, Sandbox } from './sandbox'
import { capture, catalogOf, compareSchemas, createTableText, createViewText, driftOf, migrationDraft, objectColumns, objectText, updateScript } from './schema'
import { parseSql, SqlError } from './sqlParser'

// Answers the app's API calls from memory. Nothing here opens a network connection.

type Context = { sandbox:Sandbox, deployments:Deployments, id:string, schema:string, name:string, query:URLSearchParams, body:any, form?:FormData, accept:string }
type Handler = (context:Context) => unknown
export type Backend = { fetch(input:string, init?:RequestInit):Promise<Response> }

const notInDemo = 'This action is not part of the browser demo. Install SQL Deploy Studio to use it with your own databases.'
const permissions = 'View, Query, Deploy, Approve'
export const workspaces:{ id:string, name:string, engine:DatabaseEngine }[] = [
  { id:'project:demo-sqlserver', name:'Inventory · SQL Server', engine:'sqlserver' },
  { id:'project:demo-postgresql', name:'Inventory · PostgreSQL', engine:'postgresql' },
  { id:'project:demo-mysql', name:'Inventory · MySQL', engine:'mysql' },
]
const typesFor = (engine:DatabaseEngine) => schemaTypesFor(engine).map(([value]) => value as string)
const scratchTags = ['SCRATCH', 'SANDBOX', 'VERIFY']
const download = (value:unknown, fileName:string) => new Response(JSON.stringify(value, null, 2), { headers:{ 'Content-Type':'application/json', 'Content-Disposition':`attachment; filename="${fileName}"` } })

function targetView(sandbox:Sandbox, connection:Connection):api.Target {
  const { id, name, tags, description, server, database } = connection
  return { id, name, tags, description, engine:sandbox.engine, environment:name, folder:'', workspaceId:sandbox.id, revision:'demo', allowBackgroundUse:false, connectionContext:contextOf(connection), editableConnectionContext:null,
    connectionStringMasked:`Server=${server};Database=${database.name};User ID=demo;Password=***` }
}

/** Value parameters become @name values; an identifier replaces {{name}} outside quotes and comments. */
function bindParameters(engine:DatabaseEngine, sql:string, definitions:api.QueryParameter[] = [], supplied:Record<string, string | null> = {}) {
  const values:Parameters = {}
  const identifiers = new Map<string, string>()
  for (const { name, type, required, identifier } of definitions) {
    const value = supplied[name] ?? null
    if (value === null && required) throw new ApiError(400, 'Provide all required SQL parameters.')
    if (identifier) { identifiers.set(name, String(value)); continue }
    if (value === null) values[name] = null
    else if (['Int', 'BigInt', 'Decimal'].includes(type)) {
      if (!(type === 'Decimal' ? /^-?\d+(\.\d+)?$/ : /^-?\d+$/).test(value)) throw new ApiError(400, `Parameter ${name} is not a valid ${type}.`)
      values[name] = Number(value)
    } else if (type === 'Bit') {
      if (!/^(true|false|0|1)$/i.test(value)) throw new ApiError(400, `Parameter ${name} is not a valid Bit.`)
      values[name] = /^(true|1)$/i.test(value)
    } else values[name] = value
  }
  const text = sql.replace(/--[^\n]*|\/\*[\s\S]*?\*\/|'(?:''|[^'])*'|"[^"]*"|\{\{(\w+)\}\}/g, (match, name?:string) => {
    if (!name) return match
    const value = identifiers.get(name)
    if (!value || !/^[A-Za-z_]\w{0,62}$/.test(value)) throw new ApiError(400, 'Use one identifier of up to 63 ASCII letters, digits and underscores.')
    return quoteIdentifier(value, engine)
  })
  return { sql:text, values }
}

function runOn(connection:Connection, sql:string, values:Parameters):api.QueryTargetResult {
  const started = performance.now()
  const { batches, messages } = runScript(connection.database, sql, values)
  const elapsed = Math.max(1, Math.round((performance.now() - started) / batches.length))
  const sets = batches.flatMap(batch => batch.sets).map(({ columns, rows }):api.QueryResult => ({ columns, rows, rowCount:rows.length, truncated:false }))
  const affected = batches.reduce<number | null>((sum, batch) => batch.affected === undefined ? sum : (sum ?? 0) + batch.affected, null)
  const error = batches.find(batch => batch.error)?.error
  const first = sets[0] ?? { columns:[], rows:[], rowCount:0, truncated:false }
  return { targetId:connection.id, targetName:connection.name, connectionContext:contextOf(connection), error, result:{ ...first, resultSets:sets, messages, recordsAffected:affected, error,
    batches:batches.map((batch, index) => ({ batchNumber:index + 1, startLine:batch.startLine, endLine:batch.endLine, succeeded:!batch.error, elapsedMilliseconds:elapsed, recordsAffected:batch.affected ?? null, error:batch.error ?? null, errorLine:batch.errorLine ?? null, messages:[] })) } }
}

async function query({ sandbox, body, accept }:Context) {
  if (!body.sql?.trim()) throw new ApiError(400, 'Enter a query.')
  const targetIds = [...new Set<string>(body.targetIds ?? [])]
  if (!targetIds.length) throw new ApiError(400, 'Select at least one available connection.')
  if (body.compare && targetIds.length < 2) throw new ApiError(400, 'Select at least two different connections to compare.')
  const targets = targetIds.map(id => sandbox.connection(id))
  const { sql, values } = bindParameters(sandbox.engine, body.sql, body.parameterDefinitions, body.parameters)
  if (body.compare) {
    let single = false
    try { const statements = parseSql(sql, sandbox.engine); single = statements.length === 1 && statements[0].k === 'select' }
    catch (error) { if (error instanceof SqlError) throw new ApiError(400, error.message); throw error }
    if (!single) throw new ApiError(400, sandbox.engine === 'sqlserver' ? 'Compare mode requires a single read-only SELECT statement.' : 'Use one simple SELECT without comments, locking clauses or custom functions for native comparison.')
  }
  const results = targets.map(target => runOn(target, sql, values))
  if (body.recordHistory) sandbox.queryHistory.unshift({ id:crypto.randomUUID(), sql:body.sql, executedAtUtc:new Date().toISOString(), parameters:body.parameterDefinitions ?? [] })
  if (!accept.includes('application/x-ndjson')) return results
  const events = [...results.flatMap(result => [...result.result!.batches!.map(batch => ({ type:'batch', targetId:result.targetId, targetName:result.targetName, batch })), { type:'target', result }]), { type:'complete', results }]
  return new Response(events.map(event => JSON.stringify(event) + '\n').join(''), { headers:{ 'Content-Type':'application/x-ndjson' } })
}

function databaseObject({ sandbox, id, schema, name }:Context) {
  const { database } = sandbox.connection(id)
  const found = findTable(database, [schema, name]) ?? findView(database, [schema, name])
  if (!found) throw new ApiError(404, 'The database object was not found.')
  return { database, found, isTable:'columns' in found }
}

type EndpointSide = { schema:ReturnType<typeof capture>, label:string }
function endpoint(sandbox:Sandbox, value:api.SchemaEndpoint, types:string[]):EndpointSide {
  if (value?.targetId) { const connection = sandbox.connection(value.targetId); return { schema:capture(connection.database, types), label:connection.name } }
  const snapshot = sandbox.snapshots.find(item => item.id === value?.snapshotId)
  if (!snapshot) throw new ApiError(400, 'Choose an available connection or snapshot for both sides.')
  return { schema:snapshot.schema.filter(item => types.includes(item.type)), label:snapshotLabel(snapshot) }
}
const snapshotLabel = (item:api.SchemaSnapshotSummary) => `${item.sourceTargetName} · ${item.environment}${item.description ? ` (${item.description})` : ''}`
function sides({ sandbox, body }:Context):[EndpointSide, EndpointSide] {
  const types = body.objectTypes?.length ? body.objectTypes : typesFor(sandbox.engine)
  return [endpoint(sandbox, body.source, types), endpoint(sandbox, body.destination, types)]
}
const snapshotSummary = ({ schema:_, ...summary }:Sandbox['snapshots'][number]):api.SchemaSnapshotSummary => summary
function snapshot({ sandbox, id }:Context) {
  const found = sandbox.snapshots.find(item => item.id === id)
  if (!found) throw new ApiError(404, 'The snapshot was not found.')
  return found
}

function selectTargets({ sandbox, body }:Context) {
  const wanted = (body?.tags ?? []).map((tag:string) => tag.toLowerCase())
  const found = sandbox.connections.filter(item => body?.targetIds?.length ? body.targetIds.includes(item.id) : !wanted.length || item.tags.some(tag => wanted.includes(tag.toLowerCase())))
  if (!found.length) throw new ApiError(400, 'There are no matching connections.')
  return found
}

async function fleetStatus(context:Context):Promise<api.MigrationStatusReport> {
  const migrations = await loadMigrations(context.sandbox.files)
  const targets = selectTargets(context).map((connection):api.MigrationTargetStatus => {
    const cells = Object.fromEntries(migrations.map(({ version, hash }):[string, api.MigrationCell] => {
      const applied = connection.history.find(item => item.version === version)
      return [version, applied ? { state:applied.hash === hash ? 'Applied' : 'Drifted', appliedAt:applied.appliedAt, appliedBy:applied.appliedBy } : { state:'Pending' }]
    }))
    const count = (state:api.MigrationState) => Object.values(cells).filter(cell => cell.state === state).length
    return { targetId:connection.id, targetName:connection.name, tags:connection.tags, error:null, hasHistoryTable:true, cells, applied:count('Applied'), pending:count('Pending'), drifted:count('Drifted'), orphaned:0 }
  })
  return { migrations:migrations.map(({ version, file, down }) => ({ version, file, hasDown:!!down, duplicate:false, missingFile:false })), targets, generatedAt:new Date().toISOString() }
}

/** Applies the migrations and their Down scripts to the scratch database, then compares its schema with how it started. */
async function verify({ sandbox, body }:Context):Promise<api.MigrationVerification> {
  const scratch = sandbox.connection(body.scratchTargetId)
  if (!scratch.tags.some(tag => scratchTags.includes(tag))) throw new ApiError(400, `Verification applies and rolls back migrations for real, so it only runs on a connection tagged ${scratchTags.join(' or ')}.`)
  if (!body.versions?.length) throw new ApiError(400, 'Choose at least one migration to verify.')
  const versions:string[] = body.versions
  const selected = (await loadMigrations(sandbox.files)).filter(item => versions.includes(item.version))
  const steps:api.VerifyStep[] = [], log:string[] = []
  let differences:api.VerifyDifference[] = [], upChangedObjects = 0
  const result = (passed:boolean) => ({ passed, scratchTargetName:scratch.name, versions, steps, differences, upChangedObjects, log })
  const problems = selected.flatMap(item => !item.down ? [`${item.version}: it has no Down script to verify`] : scratch.history.some(row => row.version === item.version) ? [`${item.version}: it is already applied on the scratch database`] : transactionProblem(item, sandbox.engine) ?? [])
  if (problems.length) { steps.push({ name:'Check migrations', status:'Failed', detail:problems.join('; ') }); return result(false) }
  const release = await scratch.lock()
  try {
    const { database } = scratch
    const run = (name:string, list:typeof selected, direction:'Up' | 'Down') => {
      try { for (const item of list) { log.push(`${direction} migration ${item.version}.`); runMigration(database, direction === 'Up' ? item.up : item.down) } return true }
      catch (error) { steps.push({ name, status:'Failed', detail:(error as Error).message }); return false }
    }
    steps.push({ name:'Check migrations', status:'Passed', detail:`${selected.length} migration(s) ready, each with an Up and a Down script.` })
    const before = capture(database), saved = cloneDatabase(database)
    steps.push({ name:'Read schema before', status:'Passed', detail:`${before.length} objects.` })
    if (!run('Apply Up', selected, 'Up')) {
      Object.assign(database, { tables:saved.tables, views:saved.views })
      steps.push({ name:'Clean up', status:'Info', detail:'Rolled back any confirmed partial application.' })
      return result(false)
    }
    steps.push({ name:'Apply Up', status:'Passed', detail:`Applied ${selected.map(item => item.version).join(', ')}.` })
    upChangedObjects = compareSchemas(before, capture(database)).filter(item => item.status !== 'Identical').length
    steps.push({ name:'Schema after Up', status:'Info', detail:`${upChangedObjects} captured object(s) changed.` })
    if (!run('Apply Down', [...selected].reverse(), 'Down')) { steps.push({ name:'Compare schema', status:'Skipped', detail:'The scratch database still has the migration applied.' }); return result(false) }
    steps.push({ name:'Apply Down', status:'Passed', detail:`Rolled back ${selected.map(item => item.version).reverse().join(', ')}.` })
    differences = compareSchemas(before, capture(database)).filter(item => item.status !== 'Identical').map(item => ({ key:item.key, type:item.type, status:item.status === 'SourceOnly' ? 'Missing after Down' : item.status === 'DestinationOnly' ? 'Left behind by Down' : 'Different after Down' }))
    steps.push({ name:'Compare schema', status:differences.length ? 'Failed' : 'Passed', detail:differences.length ? `${differences.length} object(s) differ from before.` : 'The schema is the same as before.' })
    return result(!differences.length)
  } finally { release() }
}

async function migrationList(sandbox:Sandbox):Promise<api.MigrationFile[]> {
  const parsed = await loadMigrations(sandbox.files)
  return Promise.all(parsed.map(async item => {
    const { file, content, modifiedAt, topic, releaseVersion, step } = sandbox.files.find(other => other.file === item.file)!
    return { file, version:item.version, hasDown:!!item.down, modifiedAt, revision:await sha256(content), topic, releaseVersion, step }
  }))
}
function saveMigration(sandbox:Sandbox, name:string, content:string, overwrite:boolean, metadata:Partial<api.MigrationMetadata> = {}) {
  if (!content?.trim()) throw new ApiError(400, 'The migration is empty.')
  let file = (name ?? '').trim().split(/[\\/]/).at(-1)!.replace(/[<>:"|?*]/g, '_')
  if (!file) throw new ApiError(400, 'A file name is required.')
  if (!/\.sql$/i.test(file)) file += '.sql'
  if (file.startsWith('.') || file.length > 150) throw new ApiError(400, 'Choose a shorter file name that does not start with a dot.')
  const version = versionOf(file)
  const existing = sandbox.files.find(item => item.file === file)
  const sameVersion = sandbox.files.find(item => item.file !== file && versionOf(item.file) === version)
  if (existing && !overwrite) throw new ApiError(409, `A migration named ${file} already exists.`)
  if (sameVersion) throw new ApiError(409, `Version ${version} is already used by ${sameVersion.file}. Choose a different version.`)
  const saved = { topic:'', releaseVersion:'', step:0, ...existing, ...metadata, file, content, modifiedAt:new Date().toISOString() }
  sandbox.files = [...sandbox.files.filter(item => item !== existing), saved]
  return { file, version }
}

function addReview({ deployments, id, body }:Context) {
  const run = deployments.get(id)
  if (!['Comment', 'Decision', 'Ticket', 'ReleaseNotes'].includes(body.kind) || !body.body?.trim()) throw new ApiError(400, 'Use a supported review entry kind and 1–8000 characters of plain text.')
  if (body.kind === 'Ticket' && !/^https:\/\/[^@\s]+$/.test(body.ticketUrl ?? '')) throw new ApiError(400, 'Ticket links must be HTTPS URLs without embedded credentials.')
  const entry = { id:run.reviews.length + 1, authorName:visitor, kind:body.kind, body:body.body.trim(), decision:body.decision, ticketUrl:body.ticketUrl, createdAtUtc:new Date().toISOString(), releaseSha256:run.release.sha256, planSha256:run.plan.sha256 }
  run.reviews.push(entry)
  return entry
}

/** Every endpoint the demo answers. The templates match the routes of the real controllers, which a test checks. */
export const routes:[method:string, template:string, handler:Handler][] = [
  ['GET', '/api/auth/me', ({ sandbox }) => ({ name:visitor, canApprove:true, canApproveOwnRequests:true, userId:'demo-visitor', workspaceId:sandbox.id })],
  ['GET', '/api/workspace/profiles/{targetId}', () => []],
  ['GET', '/api/account/queries', ({ sandbox }) => sandbox.queries],
  ['PUT', '/api/account/queries', ({ sandbox, body }) => {
    const asset:api.QueryAsset = { id:body.id ?? crypto.randomUUID(), name:body.name, sql:body.sql, kind:body.kind ?? 'Query', parameters:body.parameters ?? [], revision:crypto.randomUUID() }
    sandbox.queries = [...sandbox.queries.filter(item => item.id !== asset.id), asset]
    return asset
  }],
  ['DELETE', '/api/account/queries/{id}', ({ sandbox, id }) => { sandbox.queries = sandbox.queries.filter(item => item.id !== id) }],
  ['GET', '/api/account/query-history', ({ sandbox }) => sandbox.queryHistory],
  ['DELETE', '/api/account/query-history', ({ sandbox }) => { sandbox.queryHistory = [] }],

  ['GET', '/api/targets', ({ sandbox }) => sandbox.connections.map(connection => targetView(sandbox, connection))],
  ['GET', '/api/targets/{id}', ({ sandbox, id }) => targetView(sandbox, sandbox.connection(id))],
  ['POST', '/api/queries', query],
  ['GET', '/api/explorer/targets/{targetId}/catalog', ({ sandbox, id }) => catalogOf(sandbox.connection(id).database)],
  ['GET', '/api/explorer/targets/{targetId}/relationships', ({ sandbox, id }) => sandbox.connection(id).database.tables.flatMap(table => table.foreignKeys.map((key):api.DatabaseRelationship => ({
    foreignKeyName:key.name, fromSchema:table.schema, fromTable:table.name, fromColumn:key.column, toSchema:table.schema, toTable:key.table, toColumn:key.references, isDisabled:false })))],
  ['GET', '/api/explorer/targets/{targetId}/objects/{schema}/{name}', context => {
    const { database, found, isTable } = databaseObject(context)
    return { engine:database.engine, schema:found.schema, name:found.name, type:isTable ? 'table' : 'view', definition:'columns' in found ? database.engine === 'sqlserver' ? null : createTableText(found, database.engine) : createViewText(found, database.engine), definitionTruncated:false, columns:objectColumns(database, found), parameters:[] } satisfies api.DatabaseObjectDetail
  }],
  ['GET', '/api/explorer/targets/{targetId}/objects/{schema}/{name}/script', context => {
    const { database:{ engine }, found } = databaseObject(context)
    const action = context.query.get('action') ?? 'create'
    if (action === 'drop') return { schema:found.schema, name:found.name, type:'columns' in found ? 'table' : 'view', script:`DROP ${'columns' in found ? 'TABLE' : 'VIEW'} ${objectText(engine, found)};` }
    if ('columns' in found) { if (action !== 'create') throw new ApiError(400, 'Tables can be scripted as CREATE or DROP.'); return { schema:found.schema, name:found.name, type:'table', script:createTableText(found, engine) } }
    const verb = action === 'alter' && engine !== 'postgresql' ? 'ALTER VIEW' : action === 'create' ? 'CREATE VIEW' : engine === 'sqlserver' ? 'CREATE OR ALTER VIEW' : 'CREATE OR REPLACE VIEW'
    return { schema:found.schema, name:found.name, type:'view', script:createViewText(found, engine).replace(/^CREATE VIEW/, verb) }
  }],

  ['POST', '/api/schema-compare', (context):api.SchemaCompareResult => { const [source, destination] = sides(context); return { sourceLabel:source.label, destinationLabel:destination.label, objects:compareSchemas(source.schema, destination.schema, context.body.options) } }],
  ['POST', '/api/schema-compare/script', context => { const [source, destination] = sides(context); const { script, objectCount, issues } = updateScript(source.schema, destination.schema, context.body.objectKeys, !!context.body.includeDrops, context.body.options); return { script, objectCount, issues } }],
  ['POST', '/api/schema-compare/migration', context => { const [source, destination] = sides(context); return migrationDraft(source.schema, destination.schema, context.body, [source.label, destination.label], visitor) }],
  ['POST', '/api/schema-compare/export', context => {
    const [source, destination] = sides(context)
    return download({ note:'Exported by the SQL Deploy Studio browser demo. All data is synthetic.', source, destination, comparison:compareSchemas(source.schema, destination.schema, context.body.options),
      script:updateScript(source.schema, destination.schema, context.body.objectKeys, !!context.body.includeDrops, context.body.options).script }, `schema-compare-${source.label}-to-${destination.label}.json`.replace(/[^\w.-]+/g, '_'))
  }],
  ['GET', '/api/schema-compare/name-overrides', () => []],
  ['GET', '/api/schema-snapshots', ({ sandbox }) => sandbox.snapshots.map(snapshotSummary)],
  ['GET', '/api/schema-snapshots/{id}', (context):api.SchemaSnapshotDetail => { const found = snapshot(context); return { ...snapshotSummary(found), objects:found.schema.map(({ key, schema, name, type }) => ({ key, schema, name, type })) } }],
  ['POST', '/api/schema-snapshots', ({ sandbox, body }) => {
    if (!body.environment?.trim()) throw new ApiError(400, 'Environment is required.')
    return snapshotSummary(sandbox.addSnapshot(sandbox.connection(body.targetId), { ...body, objectTypes:body.objectTypes?.length ? body.objectTypes : typesFor(sandbox.engine) }, visitor, new Date().toISOString()))
  }],
  ['DELETE', '/api/schema-snapshots/{id}', context => { const found = snapshot(context); context.sandbox.snapshots = context.sandbox.snapshots.filter(item => item !== found) }],

  ['GET', '/api/migrations', ({ sandbox }) => migrationList(sandbox)],
  ['GET', '/api/migrations/personal', () => []],
  ['GET', '/api/migrations/lint', async ({ sandbox, query }) => { const versions = query.getAll('versions'); return (await loadMigrations(sandbox.files)).filter(item => !versions.length || versions.includes(item.version)).map(item => lint(item, sandbox.engine)) }],
  ['GET', '/api/migrations/{fileName}', async ({ sandbox, id }):Promise<api.MigrationScript> => {
    const found = sandbox.files.find(item => item.file === id)
    if (!found) throw new ApiError(404, 'The migration was not found.')
    const { file, content, topic, releaseVersion, step } = found
    return { file, version:versionOf(file), content, revision:await sha256(content), topic, releaseVersion, step }
  }],
  ['POST', '/api/migrations', ({ sandbox, body }) => saveMigration(sandbox, body.fileName, body.content, !!body.overwrite, body.metadata)],
  ['POST', '/api/migrations/upload', async ({ sandbox, form }) => {
    const file = form?.get('file')
    const refuse = (message:string) => new Response(message, { status:400 })
    if (!(file instanceof File) || !file.size) return refuse('No file')
    if (!/\.sql$/i.test(file.name)) return refuse('Only .sql files allowed')
    if (file.size > 1024 * 1024) return refuse('The browser demo accepts migrations of up to 1 MB.')
    return saveMigration(sandbox, file.name, await file.text(), true)
  }],
  ['POST', '/api/migrations/adapt', ({ sandbox, body }) => { if (!body.content?.trim()) throw new ApiError(400, 'The migration is empty.'); return adapt(body.content, body.fileName ?? 'migration.sql', body.engine ?? sandbox.engine) }],
  ['GET', '/api/releases', () => []],

  ['GET', '/api/deployments', ({ deployments }) => deployments.list()],
  ['POST', '/api/deployments', async ({ deployments, body }) => { const run = await deployments.create(body, visitor); return { deploymentId:run.id, status:run.status, releaseId:run.release.id, releaseSha256:run.release.sha256, planId:run.plan.id, planSha256:run.plan.sha256 } }],
  ['GET', '/api/deployments/{id}', ({ deployments, id }) => deployments.detail(id)],
  ['GET', '/api/deployments/{id}/scripts', ({ deployments, id }) => deployments.get(id).scripts],
  ['GET', '/api/deployments/{id}/release', ({ deployments, id }) => deployments.get(id).release],
  ['GET', '/api/deployments/{id}/plan', ({ deployments, id }) => deployments.get(id).plan],
  ['GET', '/api/deployments/{id}/approvals', ({ deployments, id }) => deployments.get(id).approvals],
  ['GET', '/api/deployments/{id}/validation', () => []],
  ['GET', '/api/deployments/{id}/attempts', ({ deployments, id }) => deployments.get(id).attempts],
  ['GET', '/api/deployments/{id}/steps', ({ deployments, id }) => ({ reconciledAtUtc:null, reconciledBy:null, reconciliationNotes:null, steps:deployments.get(id).steps })],
  ['GET', '/api/deployments/{id}/preview', ({ deployments, id }) => deployments.preview(id)],
  ['POST', '/api/deployments/{id}/approve', ({ deployments, id }) => deployments.approve(id, visitor).result],
  ['POST', '/api/deployments/{id}/reject', ({ deployments, id, body }) => deployments.reject(id, visitor, body?.reason)],
  ['POST', '/api/deployments/{id}/cancel', ({ deployments, id, body }) => deployments.cancel(id, visitor, body?.reason)],
  ['POST', '/api/deployments/{id}/pause', ({ deployments, id }) => deployments.pause(id, visitor, true)],
  ['POST', '/api/deployments/{id}/resume', ({ deployments, id }) => deployments.pause(id, visitor, false)],
  ['GET', '/api/deployments/{deploymentId}/log-replay', ({ deployments, id, query }) => {
    const after = Number(query.get('after') ?? 0), limit = Number(query.get('limit') ?? 500)
    const entries = deployments.get(id).logs.map((entry, index) => ({ cursor:index + 1, id:`${id}-${index + 1}`, targetId:entry.targetId, level:entry.level, message:entry.message, timestamp:entry.timestamp })).slice(after)
    const page = entries.slice(0, limit)
    return { entries:page, nextCursor:page.at(-1)?.cursor ?? after, hasMore:entries.length > limit, coverage:'Retained authorized entries only.' }
  }],
  ['GET', '/api/deployments/{deploymentId}/reviews', ({ deployments, id }) => { const run = deployments.get(id); return { releaseSha256:run.release.sha256, planSha256:run.plan.sha256, items:[...run.reviews].reverse(), nextBefore:null } }],
  ['POST', '/api/deployments/{deploymentId}/reviews', addReview],
  ['GET', '/api/deployments/{deploymentId}/evidence', ({ deployments, id }) => { const { library:_, ...run } = deployments.get(id); return download({ note:'Exported by the SQL Deploy Studio browser demo. All data is synthetic.', ...run }, `deployment-${id}-evidence.json`) }],

  ['POST', '/api/fleet/status', fleetStatus],
  ['POST', '/api/fleet/drift', (context):api.SchemaDriftReport => {
    const { sandbox, body } = context
    const baseline = sandbox.snapshots.find(item => item.id === body.snapshotId)
    if (!baseline) throw new ApiError(400, 'Choose a baseline snapshot.')
    const targets = selectTargets(context).map(connection => ({ targetId:connection.id, targetName:connection.name, tags:connection.tags, ...driftOf(baseline.schema, connection.database, baseline.objectTypes, body.options) }))
    return { snapshotId:baseline.id, snapshotLabel:snapshotLabel(baseline), objectTypes:baseline.objectTypes, baselineObjectCount:baseline.schema.length, targets:targets.sort((left, right) => Number(left.inSync) - Number(right.inSync) || left.targetName.localeCompare(right.targetName)), generatedAt:new Date().toISOString() }
  }],
  ['GET', '/api/fleet/verify-settings', () => ({ allowedTags:scratchTags })],
  ['POST', '/api/fleet/verify', verify],
  ['GET', '/api/fleet/orphaned-history/{targetId}', ({ sandbox, id }) => ({ targetId:id, targetName:sandbox.connection(id).name, entries:[] })],
  ['GET', '/api/drift-policies', () => ({ items:[] })],
  ['GET', '/api/impact', () => ({ items:[] })],
]
// A fixed path wins over a template that would also match it, such as /migrations/lint over /migrations/{fileName}.
const matchers = [...routes].sort((left, right) => Number(left[1].includes('{')) - Number(right[1].includes('{')))
  .map(([method, template, handler]) => ({ method, handler, pattern:new RegExp(`^${template.replace(/\{(\w+)\}/g, (_, name:string) => `(?<${name}>[^/]+)`)}$`) }))

export function createBackend(options:{ startPage:string, wait?:(milliseconds:number) => Promise<void> }):Backend {
  const wait = options.wait ?? (milliseconds => new Promise<void>(resolve => { setTimeout(resolve, milliseconds) }))
  const hub = new LogHub()
  const preferences = new Map<string, { value:unknown, revision:string }>([['app', { value:{ startPage:options.startPage, defaultWorkspace:'' }, revision:'demo' }]])
  const sandboxes = new Map<string, Promise<{ sandbox:Sandbox, deployments:Deployments }>>()
  // A workspace is built when it is first opened, and lives until the page is reloaded.
  const open = (id:string) => {
    const index = workspaces.findIndex(item => item.id === id)
    if (index < 0) throw new ApiError(403, 'This workspace is not available.')
    const { name, engine } = workspaces[index]
    if (!sandboxes.has(id)) sandboxes.set(id, createSandbox(id, name, engine, index + 1, typesFor(engine)).then(sandbox => ({ sandbox, deployments:new Deployments(sandbox, { now:() => new Date(), wait, changed:runId => hub.publish(runId) }) })))
    return sandboxes.get(id)!
  }

  async function respond(method:string, url:URL, init:RequestInit | undefined):Promise<Response> {
    const { pathname } = url
    const headers = new Headers(init?.headers)
    const workspaceId = headers.get('X-SqlDeploy-Workspace') || workspaces[0].id
    const form = init?.body instanceof FormData ? init.body : undefined
    const body = typeof init?.body === 'string' && init.body ? JSON.parse(init.body) : undefined
    if (method === 'GET' && pathname === '/api/workspace/session') {
      await open(workspaceId)
      return Response.json({ userId:'demo-visitor', name:visitor, workspaceId, isAdministrator:false, workspaces:workspaces.map(({ id, name }) => ({ id, name, permissions })) })
    }
    const preference = /^\/api\/account\/preferences\/([^/]+)$/.exec(pathname)?.[1]
    if (preference && method === 'GET') return Response.json(preferences.get(preference) ?? { value:null, revision:null })
    if (preference && method === 'PUT') { const saved = { value:body.value, revision:crypto.randomUUID() }; preferences.set(preference, saved); return Response.json({ revision:saved.revision }) }
    for (const { method:expected, pattern, handler } of matchers) {
      const match = expected === method ? pattern.exec(pathname) : null
      if (!match) continue
      const { sandbox, deployments } = await open(workspaceId)
      const values = Object.fromEntries(Object.entries(match.groups ?? {}).map(([name, value]) => [name, decodeURIComponent(value)]))
      if (method === 'POST') await wait(120)
      const result = await handler({ sandbox, deployments, id:values.targetId ?? values.deploymentId ?? values.id ?? values.fileName ?? '', schema:values.schema ?? '', name:values.name ?? '', query:url.searchParams, body, form, accept:headers.get('Accept') ?? '' })
      return result instanceof Response ? result : result === undefined ? new Response(null, { status:204 }) : Response.json(result)
    }
    throw new ApiError(501, notInDemo)
  }

  return {
    async fetch(input, init) {
      const url = new URL(input, 'http://demo.invalid')
      const method = (init?.method ?? 'GET').toUpperCase()
      if (url.pathname.startsWith('/hubs/')) return hub.handle(method, url, String(init?.body ?? ''), init?.signal)
      try {
        const response = await respond(method, url, init)
        init?.signal?.throwIfAborted()
        return response
      } catch (error) {
        if (error instanceof ApiError) return Response.json({ message:error.message }, { status:error.status })
        if (error instanceof SqlError) return Response.json({ message:error.message }, { status:400 })
        throw error
      }
    },
  }
}
