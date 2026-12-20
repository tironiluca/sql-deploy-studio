import type { DatabaseEngine } from './connections'
// Throws a descriptive error on a non-2xx response instead of returning the
// error body's JSON as if it were success data. Used by the endpoints below
// where the caller needs to know *why* a call failed (e.g. a 403 from the
// approver-group policy) rather than have it look like nothing happened.
import { readQueryStream, type QueryExecutionEvent } from './sql/queryStream'
import { standaloneSessionHeaders } from './standaloneSession'
export type { QueryBatchEvent } from './sql/queryStream'
let activeWorkspace = ''
let selectedProfiles:Record<string,string>={}
export function getProfileSelections() { return selectedProfiles }
export function setProfileSelections(value:Record<string,string>) {
  selectedProfiles=value
  window.dispatchEvent(new Event('credential-selection-changed'))
}
export function setActiveWorkspace(id:string) { if(activeWorkspace!==id)selectedProfiles={}; activeWorkspace = id }
export function getActiveWorkspace() { return activeWorkspace }
export function workspaceFetch(input:string, init?:RequestInit) {
  const headers = new Headers(init?.headers)
  if (activeWorkspace && !headers.has('X-SqlDeploy-Workspace')) headers.set('X-SqlDeploy-Workspace', activeWorkspace)
  if (Object.keys(selectedProfiles).length) headers.set('X-SqlDeploy-Profiles',JSON.stringify(selectedProfiles))
  const localHeaders = standaloneSessionHeaders()
  if (localHeaders && new URL(input, window.location.href).origin === window.location.origin) {
    for (const [name, value] of Object.entries(localHeaders)) headers.set(name, value)
    return fetch(input, { ...init, headers, redirect: 'error' })
  }
  return fetch(input, { ...init, headers }).then(response => {
    if (response.status === 401 && response.headers.get('X-SqlDeploy-SignIn') === 'required')
      window.dispatchEvent(new Event('sql-deploy-sign-in-required'))
    return response
  })
}
export async function apiFetch(input: string, init?: RequestInit) {
  return readApiResponse(await workspaceFetch(input, init))
}
async function readApiResponse(r:Response) {
  if (!r.ok) {
    let message = r.statusText || `Request failed (${r.status})`
    try {
      const body = await r.json()
      message = body?.message || body?.title || body?.error || message
    } catch { /* no/invalid JSON body, e.g. a bare 403 from policy auth */ }
    throw new Error(message)
  }
  if (r.status === 204) return undefined
  return r.json()
}

export type ConnectionContext = {entryId:string,profileName?:string|null,server?:string|null,database?:string|null,headerColor?:string|null,serverAlias?:string|null}
export type Target = { engine?:DatabaseEngine, editableConnectionContext?:ConnectionContext|null, connectionContext?:ConnectionContext|null, id:string, name:string, tags:string[], connectionStringMasked:string, workspaceId?:string, revision?:string, folder?:string, environment?:string, description?:string, allowBackgroundUse?:boolean|null }
export type DatabaseDiscovery = {
  engine:string, currentDatabase:string, currentDatabaseOnly:boolean, truncated:boolean,
  databases:{ name:string, edition?:string|null, serviceObjective?:string|null, elasticPoolName?:string|null }[],
}
export function discoverDatabases(connectionString:string, signal:AbortSignal, engine:DatabaseEngine = 'sqlserver'):Promise<DatabaseDiscovery> {
  return apiFetch('/api/targets/discover-databases', {
    method:'POST', headers:{ 'Content-Type':'application/json' }, body:JSON.stringify({ connectionString, engine }), signal,
  })
}
export async function listTargets(): Promise<Target[]> { return apiFetch('/api/targets') }
export async function listSqlServerTargets():Promise<Target[]> {
  return (await listTargets()).filter(target => (target.engine ?? 'sqlserver') === 'sqlserver')
}
export async function createTarget(t: {engine?:DatabaseEngine, name:string, connectionString:string, tags:string[], folder?:string, environment?:string, description?:string, allowBackgroundUse?:boolean, headerColor?:string, serverAlias?:string}): Promise<Target> {
  return apiFetch('/api/targets', {method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify(t)})
}
export async function updateTarget(id:string, t: {name:string, connectionString?:string, tags:string[], revision?:string, folder?:string, environment?:string, description?:string, allowBackgroundUse?:boolean, headerColor?:string, serverAlias?:string}): Promise<Target> {
  return apiFetch(`/api/targets/${encodeURIComponent(id)}`, {method:'PUT', headers:{'Content-Type':'application/json'}, body: JSON.stringify(t)})
}
export const targetHeaderColorsChanged = 'target-header-colors-changed'
export async function updateTargetHeaderColors(changes:{ targetId:string, revision?:string, entryId:string, headerColor:string }[]): Promise<Target[]> {
  const updated = await apiFetch('/api/targets/header-colors', {method:'PATCH', headers:{'Content-Type':'application/json'}, body:JSON.stringify(changes)})
  window.dispatchEvent(new Event(targetHeaderColorsChanged))
  return updated
}
export async function deleteTarget(id:string, revision?:string): Promise<void> {
  return apiFetch(`/api/targets/${encodeURIComponent(id)}${revision ? '?revision='+encodeURIComponent(revision):''}`, {method:'DELETE'})
}
export type MigrationMetadata = { topic:string, releaseVersion:string, step:number }
export type MigrationFile = { file:string, version:string, hasDown:boolean, modifiedAt:string, revision?:string } & Partial<MigrationMetadata>
export async function listMigrations(): Promise<MigrationFile[]> { return apiFetch('/api/migrations') }
export type MigrationScript = { file:string, version:string, content:string, revision:string } & Partial<MigrationMetadata>
export async function getMigration(file:string): Promise<MigrationScript> {
  return apiFetch(`/api/migrations/${encodeURIComponent(file)}`)
}
export async function updateMigration(file:string, content:string, revision:string, metadata?:MigrationMetadata): Promise<MigrationScript> {
  return apiFetch(`/api/migrations/${encodeURIComponent(file)}`, {method:'PUT', headers:{'Content-Type':'application/json'}, body:JSON.stringify({content, revision, metadata})})
}
export function migrationMetadata(script:Partial<MigrationMetadata>):MigrationMetadata {
  return {topic:script.topic ?? '', releaseVersion:script.releaseVersion ?? '', step:script.step ?? 0}
}
export async function updateMigrationMetadata(scripts:{file:string, revision:string, metadata:MigrationMetadata}[]):Promise<MigrationFile[]> {
  return apiFetch('/api/migrations/metadata', {method:'PUT', headers:{'Content-Type':'application/json'}, body:JSON.stringify({scripts})})
}
export type MigrationAdaptation = { sql:string, mode:'Atomic'|'External', deployable:boolean, changed:boolean, changes:string[], warnings:string[] }
// Rewrites script text so it passes the transaction policy; nothing is saved.
export async function adaptMigration(content:string, fileName?:string, engine?:DatabaseEngine): Promise<MigrationAdaptation> {
  return apiFetch('/api/migrations/adapt', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({content, fileName, engine:engine==='sqlserver'?undefined:engine})})
}
export async function listPersonalMigrations():Promise<MigrationFile[]> { return apiFetch('/api/migrations/personal') }
export async function getPersonalMigration(file:string):Promise<MigrationScript> { return apiFetch(`/api/migrations/personal/${encodeURIComponent(file)}`) }
export async function importPersonalMigrations(scripts:{file:string, revision:string}[]):Promise<{versions:string[]}> {
  return apiFetch('/api/migrations/from-personal', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({scripts})})
}
export async function deleteMigration(file:string, revision:string): Promise<void> {
  return apiFetch(`/api/migrations/${encodeURIComponent(file)}?revision=${encodeURIComponent(revision)}`, {method:'DELETE'})
}
export async function startDeployment(req:any){
  return apiFetch('/api/deployments',{method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify(req)})
}

export type CurrentUser = { name?:string, canApprove:boolean, canApproveOwnRequests?:boolean }
export async function getCurrentUser(): Promise<CurrentUser> { return apiFetch('/api/auth/me') }

export type QueryBatchOutcome = { batchNumber:number, startLine:number, endLine:number, succeeded:boolean,
  elapsedMilliseconds:number, recordsAffected?:number|null, error?:string|null, errorLine?:number|null, procedure?:string|null, procedureLine?:number|null, messages?:string[]|null }
export type QueryResult = { columns:string[], rows:any[][], rowCount:number, truncated:boolean,
  resultSets?:QueryResult[], messages?:string[], recordsAffected?:number|null, error?:string|null, batches?:QueryBatchOutcome[] }
export async function runQuery(targetId:string, sql:string): Promise<QueryResult> {
  return apiFetch(`/api/targets/${targetId}/query`,{method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify({ sql })})
}
export type QueryTargetResult = { connectionContext?:ConnectionContext|null, targetId:string, targetName:string, result?:QueryResult, error?:string }
export type QueryParameter = { name:string, type:string, required:boolean, identifier:boolean }
export type QueryAsset = { id:string, name:string, sql:string, revision:string, kind?:'Query'|'Snippet', parameters?:QueryParameter[] }
export async function runQueries(targetIds:string[], sql:string, recordHistory=false, parameterDefinitions:QueryParameter[]=[], parameters:Record<string,string|null>={}, compare=false,
  onEvent?:(event:QueryExecutionEvent) => void, signal?:AbortSignal): Promise<QueryTargetResult[]> {
  const response = await workspaceFetch('/api/queries',{method:'POST', signal, headers:{'Content-Type':'application/json', ...(onEvent ? {Accept:'application/x-ndjson'} : {})}, body: JSON.stringify({ targetIds, sql, ...(recordHistory ? {recordHistory:true}:{}), ...(parameterDefinitions.length ? {parameterDefinitions,parameters}:{}), ...(compare ? {compare:true}:{}) })})
  if (!response.ok || !response.headers.get('Content-Type')?.includes('application/x-ndjson') || !onEvent) return readApiResponse(response)
  const results = await readQueryStream(response, onEvent)
  return results.sort((a, b) => targetIds.indexOf(a.targetId) - targetIds.indexOf(b.targetId))
}

export type DatabaseObject = { engine?:DatabaseEngine, schema:string, name:string, type:'table'|'view'|'procedure'|'scalarFunction'|'tableFunction'|'userDefinedType'|'tableType'|'synonym', baseType?:string|null, isNullable?:boolean, baseObjectName?:string }
export type DatabaseScriptAction = 'create'|'alter'|'createOrAlter'|'drop'
export type DatabaseColumn = { ordinal:number, name:string, type:string, isNullable:boolean, isIdentity?:boolean, isComputed?:boolean, isGeneratedAlways?:boolean }
export type DatabaseParameter = { ordinal:number, name:string|null, type:string, isOutput:boolean, isInputOutput?:boolean }
export type DatabaseRelationship = {
  foreignKeyName:string, fromSchema:string, fromTable:string, fromColumn:string,
  toSchema:string, toTable:string, toColumn:string, isDisabled:boolean
}
export function getDatabaseRelationships(targetId:string):Promise<DatabaseRelationship[]> {
  return apiFetch(`/api/explorer/targets/${encodeURIComponent(targetId)}/relationships`)
}
export type DatabaseCatalog = {
  engine?:DatabaseEngine
  tables:{schema:string, name:string, columnCount:number}[], views:{schema:string, name:string}[],
  routines:{schema:string, name:string, type:'procedure'|'scalarFunction'|'tableFunction'}[],
  userDefinedTypes?:{schema:string, name:string, type:'userDefinedType'|'tableType', baseType:string|null, isNullable:boolean}[],
  synonyms?:{schema:string, name:string, baseObjectName:string}[],
}
export async function getDatabaseCatalog(targetId:string): Promise<DatabaseCatalog> {
  return apiFetch(`/api/explorer/targets/${encodeURIComponent(targetId)}/catalog`)
}
export type DatabaseObjectDetail = DatabaseObject & { definition:string|null, definitionTruncated:boolean, columns:DatabaseColumn[], parameters:DatabaseParameter[] }
export async function getDatabaseObject(targetId:string, object:DatabaseObject): Promise<DatabaseObjectDetail> {
  const category = object.type === 'userDefinedType' || object.type === 'tableType' ? 'types' : 'objects'
  return apiFetch(`/api/explorer/targets/${encodeURIComponent(targetId)}/${category}/${encodeURIComponent(object.schema)}/${encodeURIComponent(object.name)}`)
}
export async function getDatabaseObjectScript(targetId:string, object:DatabaseObject, action:DatabaseScriptAction): Promise<{script:string}> {
  return apiFetch(`/api/explorer/targets/${encodeURIComponent(targetId)}/objects/${encodeURIComponent(object.schema)}/${encodeURIComponent(object.name)}/script?action=${action}`)
}
export async function getDatabaseColumns(targetId:string, object:DatabaseObject): Promise<DatabaseColumn[]> {
  return (await getDatabaseObject(targetId, object)).columns
}
export async function getDatabaseParameters(targetId:string, object:DatabaseObject): Promise<DatabaseParameter[]> {
  return (await getDatabaseObject(targetId, object)).parameters
}

// A constraint that exists on both sides, identical apart from its
// auto-generated looking name (SQL Server hashes those, so they never match).
export type ConstraintNameMismatch = { kind:string, sourceName:string, destinationName:string, suggestedName:string }
export type SchemaObject = {
  key:string, schema:string, name:string, type:string, sourceDefinition?:string, destinationDefinition?:string,
  status:'Identical'|'Different'|'SourceOnly'|'DestinationOnly', canGenerateUpdate:boolean, nameMismatches?:ConstraintNameMismatch[]|null,
  renameMismatches?:ConstraintNameMismatch[]|null, columnOrderMismatch?:{sourceColumns:string[], destinationColumns:string[], canReorder:boolean, reason?:string|null}|null
}
// Either side of a compare names a live connection or a stored snapshot -
// exactly one of the two should be set.
export type SchemaEndpoint = { targetId?:string, snapshotId?:string }
export type SchemaCompareResult = { sourceLabel:string, destinationLabel:string, objects:SchemaObject[] }
export type SchemaCompareOptions = {
  ignoreCase:boolean, ignoreWhitespace:boolean, ignoreComments:boolean, ignoreIdentifierDelimiters:boolean, defaultSchema:string, ignoreDefaultSchemaQualifiers:boolean,
  ignoreColumnCollation:boolean, ignoreIdentitySeed:boolean, ignoreIncrement:boolean, ignoreWithNocheckOnCheckConstraints:boolean, ignoreWithNocheckOnForeignKeys:boolean,
  ignoreCheckConstraintValueOrder?:boolean,
  /** Column order counts as a difference, and the update script rebuilds a table through a temporary copy to match the source order. */
  matchSourceColumnOrder?:boolean,
  /** The update script stops before changing anything if a table it drops holds rows. */
  blockOnPossibleDataLoss?:boolean
}
export async function compareSchemas(source:SchemaEndpoint, destination:SchemaEndpoint, objectTypes:string[], options:SchemaCompareOptions): Promise<SchemaCompareResult> {
  return apiFetch('/api/schema-compare', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({source, destination, objectTypes, options})})
}
// Something to know before running the script: Blocked = it will fail there, Warning = it runs but leaves something broken,
// Info = something the script already handles. Blocked and warnings are also comments in the script.
export type ScriptIssue = { severity:'Blocked'|'Warning'|'Info', code:string, subject:string, message:string }
export async function buildSchemaUpdateScript(source:SchemaEndpoint, destination:SchemaEndpoint, objectKeys:string[], includeDrops:boolean, objectTypes:string[], options:SchemaCompareOptions): Promise<{script:string, objectCount:number, issues?:ScriptIssue[]|null}> {
  return apiFetch('/api/schema-compare/script', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({source, destination, objectKeys, includeDrops, objectTypes, options})})
}
// A JSON file with both captured schemas, the comparison, the update script and what is wrong with it, for understanding or reproducing a compare elsewhere.
export async function exportSchemaCompare(source:SchemaEndpoint, destination:SchemaEndpoint, objectKeys:string[]|undefined, includeDrops:boolean, objectTypes:string[], options:SchemaCompareOptions): Promise<{blob:Blob, fileName:string}> {
  const response = await workspaceFetch('/api/schema-compare/export', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({source, destination, objectKeys, includeDrops, objectTypes, options})})
  if (!response.ok) {
    let message = response.statusText || `Export failed (${response.status})`
    try { message = (await response.json())?.message || message } catch { /* no JSON body */ }
    throw new Error(message)
  }
  const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(response.headers.get('Content-Disposition') ?? '')?.[1]
  return {blob:await response.blob(), fileName:name ? decodeURIComponent(name) : 'schema-compare-export.json'}
}

// Constraint names Schema Compare ignores. Shared by all users and applied to
// every comparison, so a name only has to be marked once.
export type SchemaCompareNameOverride = { id:string, objectKey:string, schema:string, table:string, constraintName:string, createdBy:string, createdAt:string }
export async function listSchemaCompareNameOverrides(): Promise<SchemaCompareNameOverride[]> {
  return apiFetch('/api/schema-compare/name-overrides')
}
export async function createSchemaCompareNameOverrides(objectKey:string, constraintNames:string[]): Promise<SchemaCompareNameOverride[]> {
  return apiFetch('/api/schema-compare/name-overrides', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({objectKey, constraintNames})})
}
export async function deleteSchemaCompareNameOverride(id:string): Promise<void> {
  return apiFetch(`/api/schema-compare/name-overrides/${encodeURIComponent(id)}`, {method:'DELETE'})
}

// One script per database that gives each mismatched pair the same new name
// (sp_rename, guarded). Generated for review - the app never runs it.
export type ConstraintRenameScripts = { sourceLabel:string, destinationLabel:string, sourceScript:string, destinationScript:string }
export async function buildConstraintRenameScripts(source:SchemaEndpoint, destination:SchemaEndpoint, objectKey:string, renames:{sourceName:string, destinationName:string, newName:string}[]): Promise<ConstraintRenameScripts> {
  return apiFetch('/api/schema-compare/rename-script', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({source, destination, objectKey, renames})})
}

export type SchemaAdjustmentScript = { targetSide:'Source'|'Destination', targetLabel:string, script:string, objectCount:number, changeCount:number }
export type SchemaConstraintRenameProposal = {objectKey:string, sourceName:string, destinationName:string, newName:string}
export async function buildSchemaAdjustmentScript(source:SchemaEndpoint, destination:SchemaEndpoint, objectKeys:string[], targetSide:'Source'|'Destination', action:'rename-keys'|'reorder-columns', renames?:SchemaConstraintRenameProposal[]): Promise<SchemaAdjustmentScript> {
  return apiFetch(`/api/schema-compare/${action}-script`, {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({source, destination, objectKeys, targetSide, renames})})
}

export type SchemaSnapshotSummary = {
  engine?:DatabaseEngine,
  id:string, sourceTargetName:string, environment:string, description?:string, objectTypes:string[], objectCount:number, capturedBy:string, createdAt:string
}
export type SchemaSnapshotObjectSummary = { key:string, schema:string, name:string, type:string }
export type SchemaSnapshotDetail = SchemaSnapshotSummary & { objects:SchemaSnapshotObjectSummary[] }
export async function listSchemaSnapshots(): Promise<SchemaSnapshotSummary[]> {
  return apiFetch('/api/schema-snapshots')
}
export async function getSchemaSnapshot(id:string): Promise<SchemaSnapshotDetail> {
  return apiFetch(`/api/schema-snapshots/${id}`)
}
export async function createSchemaSnapshot(req:{targetId:string, environment:string, description?:string, objectTypes:string[]}): Promise<SchemaSnapshotSummary> {
  return apiFetch('/api/schema-snapshots', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(req)})
}
export async function deleteSchemaSnapshot(id:string): Promise<void> {
  return apiFetch(`/api/schema-snapshots/${id}`, {method:'DELETE'})
}

export type DatabaseCloneResult = { sourceTargetName:string, destinationTargetName:string, tableCount:number, rowCount:number }
// dataTables selects which tables also receive their rows; omit it (or pass
// undefined) to copy every table's data, matching the previous behavior.
export async function cloneDatabase(sourceTargetId:string, destinationTargetId:string, dataTables?: {schema:string, name:string}[]): Promise<DatabaseCloneResult> {
  return apiFetch('/api/database-clone', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({sourceTargetId, destinationTargetId, dataTables})})
}
export type CloneTablePreview = { schema:string, name:string, rowCount:number, hasIdentity:boolean }
export type DatabaseClonePreview = {
  sourceTargetName:string, destinationTargetName:string, destinationIsEmpty:boolean,
  schemaObjects:SchemaObject[], tables:CloneTablePreview[], totalRowCount:number
}
export async function previewDatabaseClone(sourceTargetId:string, destinationTargetId:string): Promise<DatabaseClonePreview> {
  return apiFetch('/api/database-clone/preview', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({sourceTargetId, destinationTargetId:destinationTargetId || null})})
}

export type DeploymentSummary = {
  id:string, mode:string, status:string, requestedBy:string, createdAt:string, targetCount:number, toVersion?:string, approvedBy?:string, scheduledForUtc?:string
}
export type DeploymentTargetStatus = { connectionContext?:ConnectionContext|null,
  targetId:string, targetName:string, status:string, startedAt?:string, finishedAt?:string, message?:string
}
export type DeploymentLogEntry = {
  targetId:string, targetName:string, level:string, message:string, timestamp:string
}
export type DeploymentScript = {
  id:string, targetId:string, targetName:string, version:string, fileName:string, direction:string, sql:string, capturedAt:string
}
export type DeploymentDetail = {
  id:string, mode:string, status:string, requestedBy:string, createdAt:string, toVersion?:string, versions:string[],
  approvedBy?:string, approvedAt?:string, rejectedBy?:string, rejectedAt?:string, rejectionReason?:string,
  targets:DeploymentTargetStatus[], logs:DeploymentLogEntry[],
  scheduledForUtc?:string, cancelledBy?:string, cancelledAt?:string, cancelReason?:string,
  cancellationRequestedAtUtc?:string, cancellationRequestedBy?:string, pauseRequestedAtUtc?:string, pauseRequestedBy?:string,
  logsTruncated?:boolean, canControl?:boolean, observationUntilUtc?:string
}
export type DeploymentPreviewTarget = { id:string, name:string, tags:string[] }
export type DeploymentPreviewMigration = { version:string, direction:string, sql:string, findings?:MigrationFinding[], transactionMode?:'Atomic'|'External' }
export type DeploymentApprovalPreview = {planId?:string,planSha256?:string,plan?:import('./components/DeploymentPlanView').PlanDocument,releaseId?:string,releaseSha256?:string,
  id:string, mode:string, requestedBy:string, createdAt:string, toVersion?:string,
  targets:DeploymentPreviewTarget[], migrations:DeploymentPreviewMigration[], scheduledForUtc?:string
}
export async function listDeployments(): Promise<DeploymentSummary[]> {
  return apiFetch('/api/deployments')
}
export async function getDeployment(id:string): Promise<DeploymentDetail> {
  return apiFetch(`/api/deployments/${encodeURIComponent(id)}`)
}
export async function getDeploymentScripts(id:string): Promise<DeploymentScript[]> {
  return apiFetch(`/api/deployments/${encodeURIComponent(id)}/scripts`)
}
export async function getDeploymentApprovalPreview(id:string): Promise<DeploymentApprovalPreview> {
  return apiFetch(`/api/deployments/${id}/preview`)
}
export async function approveDeployment(id:string):Promise<{deploymentId:string,status:string,policyApprovals?:{environment:string,approved:number,required:number}[]}>{
  return apiFetch(`/api/deployments/${id}/approve`,{method:'POST'})
}
export async function rejectDeployment(id:string, reason?:string){
  return apiFetch(`/api/deployments/${id}/reject`,{method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify({reason})})
}
// Withdraws a pending, scheduled or queued deployment, or asks a running one to
// stop (the server answers 202 and the run settles on its own). The requester
// may cancel their own; an approver may cancel anyone's.
export async function cancelDeployment(id:string, reason?:string){
  return apiFetch(`/api/deployments/${id}/cancel`,{method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify({reason})})
}
// Pause holds each connection before its next migration; SQL already running continues.
export async function pauseDeployment(id:string){
  return apiFetch(`/api/deployments/${id}/pause`,{method:'POST'})
}
export async function resumeDeployment(id:string){
  return apiFetch(`/api/deployments/${id}/resume`,{method:'POST'})
}

// Advisory static checks over a migration script (never blocks a deployment).
export type MigrationFinding = { severity:'High'|'Warning'|'Info', code:string, message:string, line?:number }
export type MigrationLint = { version:string, file:string, worst?:'High'|'Warning'|'Info'|null, findings:MigrationFinding[] }
export async function lintMigrations(versions?:string[], engine?:DatabaseEngine): Promise<MigrationLint[]> {
  const query = new URLSearchParams()
  versions?.forEach(version => query.append('versions', version))
  if (engine && engine !== 'sqlserver') query.set('engine', engine)
  const suffix = query.toString()
  return apiFetch('/api/migrations/lint' + (suffix ? '?' + suffix : ''))
}
// Saves migration text as a new file. Refuses to overwrite a file or reuse a version (409).
export async function saveMigration(fileName:string, content:string, overwrite = false, metadata?:MigrationMetadata): Promise<{file:string, version:string}> {
  return apiFetch('/api/migrations', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({fileName, content, overwrite, metadata})})
}
export type SchemaMigrationDraft = { fileName:string, version:string, content:string, objectCount:number, warnings:string[] }
export async function buildSchemaMigration(source:SchemaEndpoint, destination:SchemaEndpoint, objectKeys:string[], includeDrops:boolean, objectTypes:string[], options:SchemaCompareOptions, version?:string, name?:string): Promise<SchemaMigrationDraft> {
  return apiFetch('/api/schema-compare/migration', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({source, destination, objectKeys, includeDrops, objectTypes, options, version, name})})
}

// Fleet: which migrations each connection has, drift from a baseline snapshot,
// and a sandbox round-trip check of a migration's Down script.
export type MigrationState = 'Applied'|'Pending'|'Drifted'|'Orphaned'
export type MigrationColumn = { version:string, file:string, hasDown:boolean, duplicate:boolean, missingFile:boolean }
export type MigrationCell = { state:MigrationState, appliedAt?:string, appliedBy?:string }
export type MigrationTargetStatus = {
  targetId:string, targetName:string, tags:string[], error?:string|null, hasHistoryTable:boolean,
  cells:Record<string, MigrationCell>, applied:number, pending:number, drifted:number, orphaned:number
}
export type MigrationStatusReport = { migrations:MigrationColumn[], targets:MigrationTargetStatus[], generatedAt:string }
export async function getMigrationStatus(req:{targetIds?:string[], tags?:string[]} = {}): Promise<MigrationStatusReport> {
  return apiFetch('/api/fleet/status', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(req)})
}
export type OrphanedHistoryEntry = { version:string, revision:string, appliedAt?:string|null, appliedBy?:string|null }
export type OrphanedHistoryPreview = { targetId:string, targetName:string, entries:OrphanedHistoryEntry[] }
export async function getOrphanedHistory(targetId:string):Promise<OrphanedHistoryPreview> {
  return apiFetch(`/api/fleet/orphaned-history/${encodeURIComponent(targetId)}`)
}
export async function deleteOrphanedHistory(targetId:string,entries:{version:string,revision:string}[]):Promise<{targetId:string,deletedVersions:string[]}> {
  return apiFetch('/api/fleet/orphaned-history/delete',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({targetId,entries,confirmed:true})})
}
export type SchemaDriftObject = { key:string, type:string, status:'Missing'|'Extra'|'Different' }
export type SchemaDriftTarget = {
  targetId:string, targetName:string, tags:string[], error?:string|null, identical:number, different:number, missing:number, extra:number,
  inSync:boolean, objects:SchemaDriftObject[], objectsTruncated:boolean
}
export type SchemaDriftReport = { snapshotId:string, snapshotLabel:string, objectTypes:string[], baselineObjectCount:number, targets:SchemaDriftTarget[], generatedAt:string }
export async function getSchemaDrift(req:{snapshotId:string, targetIds?:string[], tags?:string[], options?:SchemaCompareOptions}): Promise<SchemaDriftReport> {
  return apiFetch('/api/fleet/drift', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(req)})
}
export type VerifyStep = { name:string, status:'Passed'|'Failed'|'Skipped'|'Info', detail?:string|null }
export type VerifyDifference = { key:string, type:string, status:string }
export type MigrationVerification = {
  passed:boolean, scratchTargetName:string, versions:string[], steps:VerifyStep[], differences:VerifyDifference[], upChangedObjects:number, log:string[]
}
export async function getVerifySettings(): Promise<{allowedTags:string[]}> { return apiFetch('/api/fleet/verify-settings') }
export async function verifyMigrations(scratchTargetId:string, versions:string[]): Promise<MigrationVerification> {
  return apiFetch('/api/fleet/verify', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({scratchTargetId, versions})})
}

// Notifications are configured on the server; the UI only reports status and sends a test.
export type NotificationStatus = { webhook:boolean, webhookFormat?:string|null, email:boolean, events:string[], baseUrl?:string|null }
export type NotificationTestResult = { sent:boolean, channels:string[], errors:string[] }
export async function getNotificationStatus(): Promise<NotificationStatus> { return apiFetch('/api/notifications/status') }
export async function sendTestNotification(): Promise<NotificationTestResult> { return apiFetch('/api/notifications/test', {method:'POST'}) }

export type PipelineStage = {
  stageIndex:number, stageName:string, deploymentId:string, status:string, targetCount:number, observationUntilUtc?:string
}
export type PipelineSummary = {
  id:string, label?:string, mode:string, createdAt:string, requestedBy:string, stageCount:number, overallStatus:string
}
export type PipelineDetail = {
  id:string, label?:string, mode:string, createdAt:string, requestedBy:string, stages:PipelineStage[]
}
export async function createPipeline(req: {label?:string, mode:string, versions:string[], toVersion?:string, stages:{name:string, targetIds:string[]}[]}){
  return apiFetch('/api/pipelines',{method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(req)})
}
export async function listPipelines(): Promise<PipelineSummary[]> {
  return apiFetch('/api/pipelines')
}
export async function getPipeline(id:string): Promise<PipelineDetail> {
  return apiFetch(`/api/pipelines/${id}`)
}

export type SchemaPollingOptions = { objectTypes:string[], comparison:SchemaCompareOptions, ignoreDefaultConstraintNames:boolean }
export type SchemaPollingTask = {
  id:string, targetId:string, pollIntervalMinutes:number, repositoryUrl:string, branch:string,
  createdBy:string, enabled:boolean, nextDueAtUtc:string, createdAtUtc:string, updatedAtUtc:string, alias?:string, options?:SchemaPollingOptions
}
export type SchemaPollingTaskRequest = {
  targetId?:string, pollIntervalMinutes:number, repositoryUrl:string, branch:string, personalAccessToken:string, enabled:boolean, alias?:string, credentialSourceTaskId?:string, repositoryCredentialId?:string, profileId?:string, options?:SchemaPollingOptions
}
export type SchemaPollingRun = { baselineRevision?:string|null, captureAttemptCount?:number,
  id:string, taskId:string, scheduledAtUtc:string, startedAtUtc:string, finishedAtUtc?:string, status:string,
  objectCount:number, addedCount:number, changedCount:number, removedCount:number, attemptCount:number,
  retryAtUtc?:string, commitHash?:string, error?:string, outOfBand?:boolean
}
export type SchemaPollingQueueItem = Pick<SchemaPollingRun, 'id'|'taskId'|'startedAtUtc'|'status'|'retryAtUtc'|'error'|'attemptCount'|'captureAttemptCount'> & {
  taskName:string, connectionName:string, branch:string
}
export type SchemaPollingStartResult = { taskId:string, runId:string|null, statusCode:number, error?:string|null }
export async function listSchemaPollingTasks(): Promise<SchemaPollingTask[]> {
  return apiFetch('/api/schema-polling/tasks')
}
export async function listSchemaPollingQueue(signal?:AbortSignal): Promise<SchemaPollingQueueItem[]> {
  return apiFetch('/api/schema-polling/tasks/queue', { signal })
}
export async function createSchemaPollingTask(req: SchemaPollingTaskRequest & { targetId:string }): Promise<SchemaPollingTask> {
  return apiFetch('/api/schema-polling/tasks', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(req)})
}
export async function updateSchemaPollingTask(id:string, req: SchemaPollingTaskRequest): Promise<SchemaPollingTask> {
  return apiFetch(`/api/schema-polling/tasks/${id}`, {method:'PUT', headers:{'Content-Type':'application/json'}, body:JSON.stringify(req)})
}
export type SchemaPollingBulkSettings = {
  pollIntervalMinutes?:number, enabled?:boolean, objectTypes?:string[], comparison?:SchemaCompareOptions, ignoreDefaultConstraintNames?:boolean
}
export async function bulkUpdateSchemaPollingTasks(taskIds:string[], settings:SchemaPollingBulkSettings): Promise<SchemaPollingTask[]> {
  return apiFetch('/api/schema-polling/tasks/bulk', {method:'PUT', headers:{'Content-Type':'application/json'}, body:JSON.stringify({taskIds, ...settings})})
}
export async function deleteSchemaPollingTask(id:string): Promise<void> {
  return apiFetch(`/api/schema-polling/tasks/${id}`, {method:'DELETE'})
}
export async function runSchemaPollingTaskNow(id:string): Promise<{runId:string}> {
  return apiFetch(`/api/schema-polling/tasks/${id}/run-now`, {method:'POST'})
}
export async function cancelSchemaPollingRun(taskId:string, runId:string): Promise<void> {
  return apiFetch(`/api/schema-polling/tasks/${taskId}/runs/${runId}/cancel`, {method:'POST'})
}
export async function retrySchemaPollingRun(taskId:string, runId:string): Promise<{runId:string}> {
  return apiFetch(`/api/schema-polling/tasks/${taskId}/runs/${runId}/retry`, {method:'POST'})
}
export async function runSchemaPollingTasksNow(taskIds:string[]): Promise<SchemaPollingStartResult[]> {
  return apiFetch('/api/schema-polling/tasks/run-now', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({taskIds})})
}
export async function listSchemaPollingRuns(id:string, take = 100): Promise<SchemaPollingRun[]> {
  return apiFetch(`/api/schema-polling/tasks/${id}/runs?take=${take}`)
}
export async function discoverSchemaPollingBranches(repositoryUrl:string, personalAccessToken:string, credentialSourceTaskId?:string, repositoryCredentialId?:string): Promise<string[]> {
  const result = await apiFetch('/api/schema-polling/tasks/discover-branches', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({repositoryUrl, personalAccessToken, credentialSourceTaskId, repositoryCredentialId})})
  return result.branches
}
export async function discoverSchemaPollingBranchesForTask(id:string, repositoryUrl?:string): Promise<string[]> {
  const result = await apiFetch(`/api/schema-polling/tasks/${id}/discover-branches`, {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({repositoryUrl})})
  return result.branches
}
