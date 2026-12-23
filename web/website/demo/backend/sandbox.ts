import type * as api from '../../../src/api'
import type { DatabaseEngine } from '../../../src/connections'
import { createDatabase, runScript } from './database'
import type { Database } from './database'
import { Deployments } from './deployments'
import type { Environment, Run } from './deployments'
import { sha256 } from './migrations'
import type { MigrationFile } from './migrations'
import { connections, engineer, reviewer, sampleSql } from './sampleData'
import { capture } from './schema'
import type { Schema } from './schema'

// One workspace of the demo: its sample databases and everything the app has recorded about them.

export class ApiError extends Error {
  constructor(readonly status:number, message:string) { super(message) }
}
export type Applied = { version:string, hash:string, appliedAt:string, appliedBy:string }
export type Snapshot = api.SchemaSnapshotSummary & { schema:Schema }

export class Connection {
  history:Applied[] = []
  private busy:Promise<void> = Promise.resolve()
  constructor(readonly id:string, readonly name:string, readonly tags:string[], readonly description:string, readonly server:string, readonly database:Database) {}
  /** Deployments take turns on a database, as they do with the server's database lock. */
  async lock() {
    const before = this.busy
    let release = () => {}
    this.busy = new Promise(resolve => { release = resolve })
    await before
    return release
  }
}

export class Sandbox {
  readonly connections:Connection[]
  files:MigrationFile[] = []
  snapshots:Snapshot[] = []
  runs:Run[] = []
  queries:api.QueryAsset[] = []
  queryHistory:{ id:string, sql:string, executedAtUtc:string, parameters:api.QueryParameter[] }[] = []

  constructor(readonly id:string, readonly name:string, readonly engine:DatabaseEngine, index:number) {
    this.connections = connections.map((item, position) => new Connection(`00000000-0000-4000-8000-0000000000${index}${position + 1}`, item.name, [...item.tags], item.description, `${item.name.toLowerCase()}.demo.invalid`, createDatabase(engine, 'warehouse')))
  }
  connection(id?:string) {
    const found = this.connections.find(item => item.id === id)
    if (!found) throw new ApiError(404, 'One or more connections are unavailable.')
    return found
  }
  addSnapshot(connection:Connection, request:{ environment:string, description?:string, objectTypes:string[] }, capturedBy:string, createdAt:string) {
    const schema = capture(connection.database, request.objectTypes)
    const snapshot:Snapshot = { engine:this.engine, id:crypto.randomUUID(), sourceTargetName:connection.name, environment:request.environment.trim(), description:request.description?.trim() || undefined, objectTypes:request.objectTypes, objectCount:schema.length, capturedBy, createdAt, schema }
    this.snapshots.unshift(snapshot)
    return snapshot
  }
}

const day = 86_400_000
/** Builds a workspace by running its own migrations, so that its history is what the demo itself would have recorded. */
export async function createSandbox(id:string, name:string, engine:DatabaseEngine, index:number, types:string[], now = Date.now()) {
  const sandbox = new Sandbox(id, name, engine, index)
  const sample = sampleSql(engine)
  let clock = now
  const environment:Environment = { now:() => new Date(clock += 150), wait:async milliseconds => { clock += milliseconds }, changed:() => {} }
  const deployments = new Deployments(sandbox, environment)
  const load = (connection:Connection, sql?:string) => {
    const failed = sql && runScript(connection.database, sql).batches.find(batch => batch.error)
    if (failed) throw new Error(`The sample data for ${connection.name} is not valid: ${failed.error}`)
  }
  const [development, testing] = sandbox.connections
  const apply = async (versions:string[], targets:Connection[]) => (deployments.approve((await deployments.create({ mode:'Apply', targetIds:targets.map(item => item.id), versions }, engineer)).id, reviewer)).finished

  clock = now - 12 * day
  const at = (daysAgo:number) => new Date(now - daysAgo * day).toISOString()
  sandbox.files = sample.migrations.map((file, position) => ({ ...file, modifiedAt:at([12.1, 12.1, 2.1][position]) }))
  await apply(['001', '002'], sandbox.connections)
  for (const connection of sandbox.connections) {
    load(connection, sample.rows(connection.name as Parameters<typeof sample.rows>[0]))
    load(connection, sample.unmanaged[connection.name as 'Development'])
  }
  sandbox.addSnapshot(testing, { environment:'Release 1.0', description:'Approved baseline', objectTypes:types }, engineer, at(9))
  clock = now - 2 * day
  await apply(['003'], [development])
  clock = now - day / 24
  await deployments.create({ mode:'Apply', targetIds:[testing.id], versions:['003'] }, engineer)
  sandbox.queries = await Promise.all(sample.queries.map(async query => ({ ...query, id:crypto.randomUUID(), kind:'Query' as const, parameters:[], revision:await sha256(query.sql) })))
  return sandbox
}
