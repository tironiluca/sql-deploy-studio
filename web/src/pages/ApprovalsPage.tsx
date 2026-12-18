import { Fragment, useEffect, useRef, useState } from 'react'
import { PlanSummary } from '../components/DeploymentPlanView'
import * as api from '../api'
import { SqlCode } from '../sql/highlight'
import OperationLoader from '../components/OperationLoader'
import { FindingsList, FindingsSummary } from '../components/MigrationFindings'
import ApprovalRecords from '../components/ApprovalRecords'
import ReleaseReview from '../components/ReleaseReview'
import { errorMessage } from '../errors'

const isFuture = (utc?: string) => !!utc && new Date(utc).getTime() > Date.now()

export default function ApprovalsPage({ onApproved }: { onApproved: (deploymentId: string) => void }){
  const [items,setItems] = useState<api.DeploymentSummary[]>([])
  const [scheduled,setScheduled] = useState<api.DeploymentSummary[]>([])
  const [currentUser,setCurrentUser] = useState<api.CurrentUser>()
  const [busyId,setBusyId] = useState<string>()
  const [busyAction,setBusyAction] = useState<'approve'|'reject'|'cancel'>()
  const actionInFlight = useRef(false)
  const previewRequest = useRef(0)
  const [previewId,setPreviewId] = useState<string>()
  const [preview,setPreview] = useState<api.DeploymentApprovalPreview>()
  const [previewLoadingId,setPreviewLoadingId] = useState<string>()
  const [error,setError] = useState('')
  const [notice,setNotice] = useState('')

  async function load(){
    const deployments = await api.listDeployments()
    setItems(deployments.filter(d => d.status === 'PendingApproval'))
    setScheduled(deployments.filter(d => d.status === 'Scheduled').sort((a, b) => (a.scheduledForUtc ?? '').localeCompare(b.scheduledForUtc ?? '')))
  }
  useEffect(()=>{
    load().catch(() => setError('Could not load pending approvals.'))
    api.getCurrentUser().then(setCurrentUser).catch(() => setError('Could not determine your approval access.'))
    const id = setInterval(() => load().catch(() => {}), 4000)
    return () => clearInterval(id)
  }, [])

  async function togglePreview(deployment: api.DeploymentSummary) {
    const request = ++previewRequest.current
    if (previewId === deployment.id) {
      setPreviewId(undefined)
      setPreviewLoadingId(undefined)
      return
    }
    setError(''); setPreviewId(deployment.id); setPreview(undefined); setPreviewLoadingId(deployment.id)
    try {
      const next = await api.getDeploymentApprovalPreview(deployment.id)
      if (request === previewRequest.current) setPreview(next)
    } catch (e) {
      if (request === previewRequest.current) {
        setPreviewId(undefined)
        setError(errorMessage(e, 'Could not load the deployment preview.'))
      }
    } finally {
      if (request === previewRequest.current) setPreviewLoadingId(undefined)
    }
  }

  async function act(deployment: api.DeploymentSummary, action: 'approve'|'reject'|'cancel') {
    if (actionInFlight.current) return
    actionInFlight.current = true
    setError(''); setNotice(''); setBusyId(deployment.id); setBusyAction(action)
    try {
      if (action === 'approve') {
        const result=await api.approveDeployment(deployment.id)
        if(result.status==='PendingApproval') {
          setNotice('Approval recorded. '+(result.policyApprovals ?? []).map(item=>`${item.environment || 'Unassigned'}: ${item.approved} of ${item.required} approvals`).join('; '))
          await load()
        } else onApproved(deployment.id)
        return
      }
      else if (action === 'cancel') {
        const reason = window.prompt(deployment.status === 'Scheduled' ? 'Reason for cancelling this scheduled deployment (optional):' : 'Reason for withdrawing this request (optional):')
        if (reason === null) return
        await api.cancelDeployment(deployment.id, reason || undefined)
        if (previewId === deployment.id) setPreviewId(undefined)
      }
      else {
        const reason = window.prompt('Reason for rejecting this deployment (optional):')
        if (reason === null) return
        await api.rejectDeployment(deployment.id, reason || undefined)
      }
      await load()
    } catch (e) {
      setError(errorMessage(e, `${action === 'approve' ? 'Approval' : action === 'cancel' ? 'Cancellation' : 'Rejection'} failed.`))
    } finally {
      actionInFlight.current = false
      setBusyId(undefined); setBusyAction(undefined)
    }
  }

  return (
    <div className="card">
      <h2>Pending Approvals</h2>
      <p className="hint">Approve or reject deployment requests here. History remains an audit-only record.</p>
      {currentUser && !currentUser.canApprove && <p className="error-message">Your Windows account is not in the configured approver group.</p>}
      {error && <p className="error-message">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      <table className="table">
        <thead><tr><th>Requested</th><th>Mode</th><th>Available connections</th><th>Requested by</th><th>Start</th><th>Action</th></tr></thead>
        <tbody>
          {items.map(deployment => {
            const isOwnRequest = !!currentUser?.name && deployment.requestedBy.toLowerCase() === currentUser.name.toLowerCase()
            const disabled = !currentUser?.canApprove || !!busyId
            const willSchedule = isFuture(deployment.scheduledForUtc)
            return <Fragment key={deployment.id}>
              <tr>
                <td>{new Date(deployment.createdAt).toLocaleString()}</td>
                <td>{deployment.mode}</td>
                <td>{deployment.targetCount}</td>
                <td>{deployment.requestedBy}{isOwnRequest && <span className="own-request"> (your request)</span>}</td>
                <td>{deployment.scheduledForUtc ? <span className="scheduled-for">{new Date(deployment.scheduledForUtc).toLocaleString()}</span> : <span className="hint">When approved</span>}</td>
                <td><div className="button-row">
                  <button className="btn nav-button" onClick={()=>togglePreview(deployment)} disabled={busyId === deployment.id} aria-expanded={previewId === deployment.id}>
                    {previewId === deployment.id ? 'Hide preview' : 'Preview'}
                  </button>
                  <button className="btn" onClick={()=>act(deployment, 'approve')} disabled={disabled || (isOwnRequest && !currentUser?.canApproveOwnRequests)}>{busyId === deployment.id && busyAction === 'approve' ? 'Approving…' : willSchedule ? 'Approve & schedule' : 'Approve & run'}</button>
                  <button className="btn btn-danger" onClick={()=>act(deployment, 'reject')} disabled={disabled}>{busyId === deployment.id && busyAction === 'reject' ? 'Rejecting…' : 'Reject'}</button>
                  {isOwnRequest && <button className="btn nav-button" onClick={()=>act(deployment, 'cancel')} disabled={!!busyId}>{busyId === deployment.id && busyAction === 'cancel' ? 'Withdrawing…' : 'Withdraw'}</button>}
                </div>{isOwnRequest && !currentUser?.canApproveOwnRequests && <p className="hint">Another approver must approve this request. Project administrators can approve their own requests.</p>}</td>
              </tr>
              {previewId === deployment.id && <tr className="approval-preview-row"><td colSpan={6}>
                {previewLoadingId === deployment.id && <OperationLoader message="Loading deployment preview…" compact />}
                {preview && <ApprovalPreview preview={preview} />}
              </td></tr>}
            </Fragment>
          })}
          {!items.length && <tr><td colSpan={6}>No deployments are waiting for approval.</td></tr>}
        </tbody>
      </table>

      {scheduled.length > 0 && <section className="approval-scheduled" aria-labelledby="approvals-scheduled-heading">
        <h3 id="approvals-scheduled-heading">Approved and scheduled</h3>
        <p className="hint">These are approved and will start on their own at the time shown. Cancel one here before then. A deployment never runs more than 30 minutes late: if the service is down past that, it is cancelled instead.</p>
        <table className="table">
          <thead><tr><th>Starts</th><th>Mode</th><th>Available connections</th><th>Requested by</th><th>Approved by</th><th>Action</th></tr></thead>
          <tbody>{scheduled.map(deployment => {
            const isOwnRequest = !!currentUser?.name && deployment.requestedBy.toLowerCase() === currentUser.name.toLowerCase()
            const allowed = !!currentUser?.canApprove || isOwnRequest
            return <tr key={deployment.id}>
              <td><span className="scheduled-for">{deployment.scheduledForUtc ? new Date(deployment.scheduledForUtc).toLocaleString() : '—'}</span></td>
              <td>{deployment.mode}</td>
              <td>{deployment.targetCount}</td>
              <td>{deployment.requestedBy}{isOwnRequest && <span className="own-request"> (your request)</span>}</td>
              <td>{deployment.approvedBy ?? '—'}</td>
              <td><button className="btn btn-danger" onClick={()=>act(deployment, 'cancel')} disabled={!allowed || !!busyId}>{busyId === deployment.id ? 'Cancelling…' : 'Cancel'}</button></td>
            </tr>
          })}</tbody>
        </table>
      </section>}
    </div>
  )
}

function ApprovalPreview({ preview }: { preview: api.DeploymentApprovalPreview }) {
  const allFindings = preview.migrations.flatMap(migration => migration.findings ?? [])
  return <section className="approval-preview" aria-label="Deployment approval preview">
    <h3>Deployment preview</h3>
    <ReleaseReview key={'review-'+preview.id} deploymentId={preview.id}/>
    {preview.plan && <><p className="hint" style={{overflowWrap:'anywhere'}}>Plan {preview.planId} · SHA-256 {preview.planSha256}</p><PlanSummary plan={preview.plan}/><ApprovalRecords key={'approvals-'+preview.id} deploymentId={preview.id}/></>}
    {preview.releaseSha256 && <p className="hint" style={{overflowWrap:'anywhere'}}>Immutable release {preview.releaseId} · SHA-256 {preview.releaseSha256}</p>}
    <p className="hint">{preview.mode}{preview.toVersion ? ` to version ${preview.toVersion}` : ''} · requested by {preview.requestedBy}{preview.scheduledForUtc && <> · starts <span className="scheduled-for">{new Date(preview.scheduledForUtc).toLocaleString()}</span> once approved</>}</p>
    <p className="approval-findings" role="status">Static checks: <FindingsSummary findings={allFindings} /> <span className="hint">Environment policies may block these findings; review them before approval.</span></p>
    <h4>Connections ({preview.targets.length})</h4>
    <ul className="approval-preview-targets">
      {preview.targets.map(target => <li key={target.id}>{target.name}{target.tags.length ? ` (${target.tags.join(', ')})` : ''}</li>)}
      {!preview.targets.length && <li>No matching connections are available.</li>}
    </ul>
    <h4>SQL migrations ({preview.migrations.length})</h4>
    {preview.migrations.map(migration => <div className="approval-preview-migration" key={`${migration.direction}-${migration.version}`}>
      <h5>{migration.direction} {migration.version} {!!migration.findings?.length && <FindingsSummary findings={migration.findings} />}</h5>
      {migration.transactionMode==='External' && <p className="hint">External transaction mode: this script controls its commits. SQL and its history row do not share one atomic commit. Transaction simulation is unavailable.</p>}
      {!!migration.findings?.length && <FindingsList findings={migration.findings} />}
      <pre className="sql-code"><SqlCode sql={migration.sql || '-- No SQL defined for this migration direction.'} /></pre>
    </div>)}
    {!preview.migrations.length && <p className="hint">No migrations match this deployment request.</p>}
  </section>
}
