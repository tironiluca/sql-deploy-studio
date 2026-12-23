import type * as api from '../../../src/api'
import type { PlanDocument } from '../../../src/components/DeploymentPlanView'
import { cloneDatabase, runMigration } from './database'
import { findingsFor, loadMigrations, sha256, transactionProblem } from './migrations'
import type { Migration } from './migrations'
import { ApiError } from './sandbox'
import type { Applied, Connection, Sandbox } from './sandbox'
import { parseSql, splitBatches, SqlError } from './sqlParser'

// Plays a deployment against the sample databases with the same states, steps and records as the server.

type Mode = 'Apply' | 'DryRunCompile' | 'DryRunTransaction' | 'Rollback'
type Step = { migration:Migration, direction:'Up' | 'Down', sql:string }
type StepRecord = { id:string, attemptId:string, targetId:string, targetName:string, version:string, direction:string, state:string, transactionMode:string, migrationHash:string, scriptHash:string,
  databaseServer:string, databaseName:string, message:string | null, startedAtUtc:string, finishedAtUtc?:string }
export type Run = Omit<api.DeploymentDetail, 'canControl' | 'logsTruncated'> & {
  targetIds:string[], library:Migration[], scripts:api.DeploymentScript[], steps:StepRecord[],
  attempts:{ id:string, state:string, startedAtUtc:string, heartbeatAtUtc:string, finishedAtUtc?:string }[],
  approvals:{ id:string, userName:string, planSha256:string, policyVersion:string, environments:string[], approvedAtUtc:string, expiresAtUtc:string }[],
  reviews:{ id:number, authorName:string, kind:string, body:string, decision?:string, ticketUrl?:string, createdAtUtc:string, releaseSha256:string, planSha256:string }[],
  release:{ id:string, name:string, sha256:string, contentJson:string, document:{ migrations:{ migration:Migration }[], selectedVersions:string[] } },
  plan:{ id:string, releaseId:string, sha256:string, contentJson:string, document:PlanDocument },
}
export type Environment = { now():Date, wait(milliseconds:number):Promise<void>, changed(deploymentId:string):void }

const active = ['Queued', 'Running']
const id = () => crypto.randomUUID()
export const contextOf = (connection:Connection):api.ConnectionContext => ({ entryId:connection.id, server:connection.server, database:connection.database.name })
const historyHash = (history:Applied[]) => sha256(JSON.stringify(history.map(({ version, hash }) => ({ version, hash }))))

export class Deployments {
  constructor(private readonly sandbox:Sandbox, private readonly environment:Environment) {}

  private find(runId:string) {
    const run = this.sandbox.runs.find(item => item.id === runId)
    if (!run) throw new ApiError(404, 'The deployment was not found.')
    return run
  }
  private stamp() { return this.environment.now().toISOString() }

  list():api.DeploymentSummary[] {
    return [...this.sandbox.runs].reverse().map(run => ({ id:run.id, mode:run.mode, status:run.status, requestedBy:run.requestedBy, createdAt:run.createdAt, targetCount:run.targetIds.length, toVersion:run.toVersion, approvedBy:run.approvedBy, scheduledForUtc:run.scheduledForUtc }))
  }
  get(runId:string):Run { return this.find(runId) }
  detail(runId:string):api.DeploymentDetail {
    const { targetIds, library, scripts, steps, attempts, approvals, reviews, release, plan, ...detail } = this.find(runId)
    return { ...detail, logsTruncated:false, canControl:active.includes(detail.status) }
  }

  private planSteps(connection:Connection, library:Migration[], mode:Mode, versions:string[], toVersion?:string):Step[] {
    const applied = connection.history.map(item => item.version)
    if (mode !== 'Rollback') return library.filter(item => versions.includes(item.version) && !applied.includes(item.version)).map(migration => ({ migration, direction:'Up', sql:migration.up }))
    const undo = applied.filter(version => version > toVersion!).reverse()
    const problems = undo.flatMap(version => { const found = library.find(item => item.version === version); return !found ? [`${version} (its script no longer exists)`] : found.down ? [] : [`${version} (it has no Down script)`] })
    if (problems.length) throw new ApiError(400, `Cannot roll back ${problems.join('; ')}. Nothing was rolled back; still applied: ${undo.join(', ')}.`)
    return undo.map(version => { const migration = library.find(item => item.version === version)!; return { migration, direction:'Down', sql:migration.down } })
  }

  async create(request:{ mode:Mode, targetIds?:string[], versions?:string[], toVersion?:string, scheduledForUtc?:string }, requestedBy:string):Promise<Run> {
    const { mode } = request
    const { engine } = this.sandbox
    if (!['Apply', 'DryRunCompile', 'DryRunTransaction', 'Rollback'].includes(mode)) throw new ApiError(400, 'Choose a supported deployment mode.')
    if (!request.targetIds?.length) throw new ApiError(400, 'Select at least one connection.')
    const targets = request.targetIds.map(targetId => this.sandbox.connection(targetId))
    const needsApproval = mode === 'Apply' || mode === 'Rollback'
    if (request.scheduledForUtc) {
      if (!needsApproval) throw new ApiError(400, 'Only Apply and Rollback can be scheduled; dry runs start immediately.')
      if (new Date(request.scheduledForUtc) < new Date(this.environment.now().getTime() - 60_000)) throw new ApiError(400, 'The scheduled start time is in the past.')
    }
    const toVersion = request.toVersion?.trim() || undefined
    if (mode === 'Rollback' && !toVersion) throw new ApiError(400, 'Choose the version to roll back to.')
    const library = await loadMigrations(this.sandbox.files)
    const versions = mode === 'Rollback' || !request.versions?.length ? library.map(item => item.version) : library.map(item => item.version).filter(version => request.versions!.includes(version))
    const unknown = (request.versions ?? []).find(version => !library.some(item => item.version === version))
    if (unknown) throw new ApiError(400, `Migration ${unknown} was not found.`)
    const planned = targets.map(target => ({ target, steps:this.planSteps(target, library, mode, versions, toVersion) }))
    for (const { migration } of planned.flatMap(item => item.steps)) {
      const problem = transactionProblem(migration, engine)
      if (problem) throw new ApiError(400, problem)
      if (mode === 'DryRunTransaction' && migration.mode === 'External') throw new ApiError(400, `Migration ${migration.version} uses External transaction mode and cannot be simulated with a rollback transaction.`)
    }

    const runId = id()
    const releaseDocument = { migrations:library.map(migration => ({ migration })), selectedVersions:versions }
    const releaseJson = JSON.stringify(releaseDocument)
    const release = { id:id(), name:`Deployment ${runId}`, sha256:await sha256(releaseJson), contentJson:releaseJson, document:releaseDocument }
    const document:PlanDocument = {
      releaseId:release.id, releaseSha256:release.sha256, policyVersion:'default-v1', parameters:[], identifiers:{}, profiles:[],
      targets:await Promise.all(planned.map(async ({ target, steps }) => ({
        targetId:target.id, identity:{ server:target.server, database:target.database.name }, history:target.history.map(({ version, hash }) => ({ version, hash })), historySha256:await historyHash(target.history),
        preflight:[{ code:'Connectivity', passed:true, required:true, summary:'Connection opened successfully.' }, { code:'MetadataVisibility', passed:true, required:true, summary:`DATABASE ${target.database.name}: VIEW DEFINITION` }],
        steps:await Promise.all(steps.map(async step => ({ version:step.migration.version, direction:step.direction, sqlSha256:await sha256(step.sql) }))),
      }))),
    }
    const planJson = JSON.stringify(document)
    const run:Run = {
      id:runId, mode, status:needsApproval ? 'PendingApproval' : 'Queued', requestedBy, createdAt:this.stamp(), versions:mode === 'Rollback' ? [] : versions, toVersion, scheduledForUtc:request.scheduledForUtc,
      targetIds:targets.map(target => target.id), targets:[], logs:[], library, scripts:[], steps:[], attempts:[], approvals:[], reviews:[], release,
      plan:{ id:id(), releaseId:release.id, sha256:await sha256(planJson), contentJson:planJson, document },
    }
    this.sandbox.runs.push(run)
    if (!needsApproval) void this.execute(run)
    return run
  }

  preview(runId:string):api.DeploymentApprovalPreview {
    const run = this.find(runId)
    if (run.status !== 'PendingApproval') throw new ApiError(409, `Deployment is '${run.status}', not pending approval.`)
    const rollback = run.mode === 'Rollback'
    const migrations = rollback ? run.library.filter(item => item.version > run.toVersion!).reverse() : run.library.filter(item => run.versions.includes(item.version))
    return {
      id:run.id, mode:run.mode, requestedBy:run.requestedBy, createdAt:run.createdAt, toVersion:run.toVersion, scheduledForUtc:run.scheduledForUtc,
      targets:run.targetIds.map(targetId => { const { name, tags } = this.sandbox.connection(targetId); return { id:targetId, name, tags } }),
      migrations:migrations.map(migration => { const direction = rollback ? 'Down' : 'Up'; return { version:migration.version, direction, sql:rollback ? migration.down : migration.up, findings:findingsFor(migration, this.sandbox.engine, direction), transactionMode:migration.mode } }),
      releaseId:run.release.id, releaseSha256:run.release.sha256, planId:run.plan.id, planSha256:run.plan.sha256, plan:run.plan.document,
    }
  }

  /** Records the approval and starts the run, or waits for its scheduled time. */
  approve(runId:string, userName:string) {
    const run = this.find(runId)
    if (run.status !== 'PendingApproval') throw new ApiError(409, `Deployment is '${run.status}', not pending approval.`)
    run.approvedBy = userName
    run.approvedAt = this.stamp()
    run.approvals.push({ id:id(), userName, planSha256:run.plan.sha256, policyVersion:run.plan.document.policyVersion, environments:[...new Set(run.targetIds.map(targetId => this.sandbox.connection(targetId).name))],
      approvedAtUtc:run.approvedAt, expiresAtUtc:new Date(this.environment.now().getTime() + 86_400_000).toISOString() })
    const delay = run.scheduledForUtc ? new Date(run.scheduledForUtc).getTime() - this.environment.now().getTime() : 0
    run.status = delay > 0 ? 'Scheduled' : 'Queued'
    // Browsers cannot wait longer than this in one timer; such a run stays scheduled for the visit.
    const finished = delay <= 0 ? this.execute(run) : delay < 2 ** 31 ? this.environment.wait(delay).then(() => run.status === 'Scheduled' ? this.execute(run) : undefined) : Promise.resolve()
    return { result:{ deploymentId:run.id, status:run.status, scheduledForUtc:delay > 0 ? run.scheduledForUtc : undefined }, finished }
  }
  reject(runId:string, userName:string, reason?:string) {
    const run = this.find(runId)
    if (run.status !== 'PendingApproval') throw new ApiError(409, `Deployment is '${run.status}', not pending approval.`)
    Object.assign(run, { status:'Rejected', rejectedBy:userName, rejectedAt:this.stamp(), rejectionReason:reason?.trim() || undefined })
    return { deploymentId:run.id, status:run.status }
  }
  cancel(runId:string, userName:string, reason?:string) {
    const run = this.find(runId)
    if (!['PendingApproval', 'Scheduled', ...active].includes(run.status)) throw new ApiError(409, `Deployment is '${run.status}'; it cannot be cancelled.`)
    run.cancelReason = reason?.trim() || undefined
    if (run.status === 'Running') {
      Object.assign(run, { cancellationRequestedAtUtc:this.stamp(), cancellationRequestedBy:userName })
      return { deploymentId:run.id, status:run.status, message:'Cancellation requested. Active SQL may still be running; inspect the final status and step journal.' }
    }
    Object.assign(run, { status:'Cancelled', cancelledBy:userName, cancelledAt:this.stamp() })
    return { deploymentId:run.id, status:run.status }
  }
  pause(runId:string, userName:string, pause:boolean) {
    const run = this.find(runId)
    if (!active.includes(run.status) || run.cancellationRequestedAtUtc) throw new ApiError(409, 'Only a queued, running or observing deployment without a cancellation request can be paused or resumed.')
    run.pauseRequestedAtUtc = pause ? this.stamp() : undefined
    run.pauseRequestedBy = pause ? userName : undefined
    return { deploymentId:run.id, status:run.status, message:pause ? 'Pause requested. Active SQL may continue; targets pause before their next migration.' : 'Resume requested.' }
  }

  private log(run:Run, target:Connection, level:string, message:string) {
    run.logs.push({ targetId:target.id, targetName:target.name, level, message, timestamp:this.stamp() })
    this.environment.changed(run.id)
  }

  private async execute(run:Run) {
    const { wait } = this.environment
    await wait(400)
    if (run.status === 'Cancelled') return
    run.status = 'Running'
    const attempt:Run['attempts'][number] = { id:id(), state:'Running', startedAtUtc:this.stamp(), heartbeatAtUtc:this.stamp() }
    run.attempts.push(attempt)
    const targets = run.targetIds.map(targetId => this.sandbox.connection(targetId))
    run.targets = targets.map(target => ({ targetId:target.id, targetName:target.name, status:'Pending', connectionContext:contextOf(target) }))
    const outcomes = await Promise.all(targets.map((target, index) => this.executeTarget(run, attempt.id, target, run.targets[index])))
    const committed = run.steps.some(step => step.state === 'Committed')
    if (outcomes.includes('failed')) {
      run.status = run.mode === 'Rollback' ? 'RollbackFailed' : run.mode === 'Apply' && committed ? 'PartiallyApplied' : 'Failed'
      if (run.status === 'PartiallyApplied') for (const [index, target] of targets.entries()) {
        if (!run.steps.some(step => step.targetId === target.id && step.state === 'Committed')) continue
        const recovery = 'Committed SQL remains applied. Review the step journal and validation evidence, then submit a reviewed rollback or remediation release.'
        Object.assign(run.targets[index], { status:run.status, message:recovery })
        this.log(run, target, 'warn', recovery)
      }
    } else if (outcomes.includes('cancelled')) Object.assign(run, { status:committed ? 'PartiallyApplied' : 'Cancelled', cancelledBy:run.cancellationRequestedBy, cancelledAt:this.stamp() })
    else run.status = 'Succeeded'
    run.pauseRequestedAtUtc = run.pauseRequestedBy = undefined
    Object.assign(attempt, { state:run.status, heartbeatAtUtc:this.stamp(), finishedAtUtc:this.stamp() })
    this.environment.changed(run.id)
  }

  private async executeTarget(run:Run, attemptId:string, target:Connection, status:api.DeploymentTargetStatus):Promise<'succeeded' | 'failed' | 'cancelled'> {
    const { wait } = this.environment
    const { engine } = this.sandbox
    const mode = run.mode as Mode
    const finish = (state:string, message?:string) => Object.assign(status, { status:state, finishedAt:this.stamp(), message })
    Object.assign(status, { status:'Running', startedAt:this.stamp() })
    this.log(run, target, 'info', 'Starting deployment.')
    const release = await target.lock()
    try {
      const plan = run.plan.document.targets.find(item => item.targetId === target.id)!
      if (await historyHash(target.history) !== plan.historySha256) throw new SqlError('The target identity or migration history changed after planning. Create a new plan and approval.')
      const steps = plan.steps.map(({ version, direction }) => { const migration = run.library.find(item => item.version === version)!; return { migration, direction, sql:direction === 'Up' ? migration.up : migration.down } })
      // A transaction test runs on a copy, which is then thrown away.
      const database = mode === 'DryRunTransaction' ? cloneDatabase(target.database) : target.database
      for (const { migration, direction, sql } of steps) {
        while (run.pauseRequestedAtUtc && !run.cancellationRequestedAtUtc) await wait(250)
        if (run.cancellationRequestedAtUtc) { finish('Cancelled', 'Cancelled before the next migration started.'); this.log(run, target, 'warn', 'Cancelled before the next migration started.'); return 'cancelled' }
        const step:StepRecord = { id:id(), attemptId, targetId:target.id, targetName:target.name, version:migration.version, direction, state:'Running', transactionMode:migration.mode, migrationHash:migration.hash, scriptHash:await sha256(sql),
          databaseServer:target.server, databaseName:target.database.name, message:null, startedAtUtc:this.stamp() }
        run.steps.push(step)
        run.scripts.push({ id:id(), targetId:target.id, targetName:target.name, version:migration.version, fileName:migration.file, direction, sql, capturedAt:this.stamp() })
        this.log(run, target, 'sql', engine !== 'sqlserver' ? `${direction} migration ${migration.version}.` : direction === 'Up' ? `Applying migration ${migration.version}.` : `Rolling back migration ${migration.version}.`)
        await wait(900)
        try {
          if (mode === 'DryRunCompile') for (const batch of splitBatches(sql, engine)) parseSql(batch.text, engine, batch.startLine)
          else runMigration(database, sql)
        } catch (error) {
          Object.assign(step, { state:'Failed', message:(error as Error).message, finishedAtUtc:this.stamp() })
          throw error
        }
        if (mode === 'Apply') target.history.push({ version:migration.version, hash:migration.hash, appliedAt:this.stamp(), appliedBy:run.requestedBy })
        if (mode === 'Rollback') target.history = target.history.filter(item => item.version !== migration.version)
        Object.assign(step, { state:mode === 'DryRunCompile' ? 'CompileChecked' : mode === 'DryRunTransaction' ? 'Simulated' : 'Committed', finishedAtUtc:this.stamp() })
      }
      finish('Succeeded')
      this.log(run, target, 'success', 'Done.')
      return 'succeeded'
    } catch (error) {
      if (!(error instanceof SqlError)) throw error
      finish('Failed', error.message)
      this.log(run, target, 'error', error.message)
      return 'failed'
    } finally { release() }
  }
}
