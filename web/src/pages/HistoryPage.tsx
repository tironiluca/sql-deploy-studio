import ValidationEvidence from '../components/ValidationEvidence'
import ReleaseArtifact from '../components/ReleaseArtifact'
import ReleaseReview from '../components/ReleaseReview'
import DeploymentPlanView from '../components/DeploymentPlanView'
import { useEffect, useState } from 'react'
import * as api from '../api'
import * as signalR from '@microsoft/signalr'
import { SqlCode } from '../sql/highlight'
import DeploymentSteps from '../components/DeploymentSteps'
import HistoryReconciliation from '../components/HistoryReconciliation'
import DeploymentExecutionPanel, { statusColor } from '../components/DeploymentExecutionPanel'
import { errorMessage } from '../errors'
import { standaloneSessionHeaders } from '../standaloneSession'
import '../styles/execution.css'

export default function HistoryPage({ initialDeploymentId, onOpenApprovals }: { initialDeploymentId?: string, onOpenApprovals: () => void }) {
  const [items, setItems] = useState<api.DeploymentSummary[]>([])
  const [selectedId, setSelectedId] = useState<string>()
  const [detail, setDetail] = useState<api.DeploymentDetail>()
  const [error, setError] = useState('')
  const [listError, setListError] = useState('')
  const [retry, setRetry] = useState(0)
  const [reconnect, setReconnect] = useState(0)

  useEffect(() => { if (initialDeploymentId) setSelectedId(initialDeploymentId) }, [initialDeploymentId])

  async function load() {
    try { setItems(await api.listDeployments()); setListError('') }
    catch (exception) { setListError(errorMessage(exception, 'Could not load deployments.')) }
  }
  useEffect(() => { void load(); const timer = setInterval(load, 4000); return () => clearInterval(timer) }, [])

  useEffect(() => {
    if (!selectedId) return
    setDetail(undefined); setError('')
    let cancelled = false, inFlight = false, refreshRequested = false
    async function tick() {
      if (cancelled) return
      if (inFlight) { refreshRequested = true; return }
      inFlight = true
      try {
        const next = await api.getDeployment(selectedId!)
        if (!cancelled) { setDetail(next); setError('') }
      } catch (exception) {
        if (!cancelled) setError(errorMessage(exception, 'Could not refresh deployment status.'))
      } finally {
        inFlight = false
        if (refreshRequested && !cancelled) { refreshRequested = false; void tick() }
      }
    }
    void tick()
    const timer = setInterval(tick, 3000)
    const builder = new signalR.HubConnectionBuilder()
    const localHeaders = standaloneSessionHeaders()
    // Browser WebSocket and EventSource requests cannot send the local session header.
    if (localHeaders) builder.withUrl('/hubs/logs', { headers: localHeaders, transport: signalR.HttpTransportType.LongPolling })
    else builder.withUrl('/hubs/logs')
    const connection = builder.withAutomaticReconnect().build()
    connection.on('log', (message: { deploymentId?: string }) => { if (message.deploymentId === selectedId) void tick() })
    connection.onreconnected(() => { void tick(); setReconnect(value => value + 1) })
    void connection.start().catch(() => {})
    return () => { cancelled = true; clearInterval(timer); void connection.stop() }
  }, [selectedId, retry])

  return <div className="card history-page">
    <div className="history-heading"><h2>Deployment History</h2><p className="hint">Select a request to review approval, execution, and connection results.</p></div>
    {listError && <p className="error-message" role="alert">{listError}</p>}
    <div className="history-layout">
      <div className="history-summary">
        <div className="history-table-wrap">
          <table className="table">
            <thead><tr><th>Requested</th><th>Mode</th><th>Status</th><th>Connections</th><th>By</th></tr></thead>
            <tbody>
              {items.map(deployment => <tr key={deployment.id} aria-selected={deployment.id === selectedId} onClick={() => setSelectedId(deployment.id)} style={{ cursor: 'pointer', background: deployment.id === selectedId ? 'var(--row-selected)' : undefined }}>
                <td><button className="history-select" aria-label={`Open ${deployment.mode} deployment requested ${new Date(deployment.createdAt).toLocaleString()} by ${deployment.requestedBy}`} onClick={() => setSelectedId(deployment.id)}>{new Date(deployment.createdAt).toLocaleString()}</button></td>
                <td>{deployment.mode}</td>
                <td><span className="badge" style={{ color: statusColor(deployment.status), borderColor: statusColor(deployment.status) }}>{deployment.status}</span><HistoryReconciliation deployment={deployment} onReconciled={() => void load()} /></td>
                <td>{deployment.targetCount}</td><td>{deployment.requestedBy}</td>
              </tr>)}
              {!items.length && <tr><td colSpan={5}>{listError ? 'Deployment history is unavailable.' : 'No deployments yet.'}</td></tr>}
            </tbody>
          </table>
        </div>
      </div>
      <div className="history-detail">
        {error && <p className="error-message" role="alert">{error} <button className="btn nav-button" onClick={() => setRetry(value => value + 1)}>Retry status</button></p>}
        {!detail && <p className="hint" role="status">{selectedId ? error ? 'Deployment status is unavailable.' : 'Loading deployment status…' : 'Select a deployment to see approval, per-connection status, and logs.'}</p>}
        {detail && <DeploymentExecutionPanel key={detail.id} detail={detail} reconnect={reconnect} onOpenApprovals={onOpenApprovals}
          onChanged={next => { setDetail(current => current?.id === next.id ? next : current); void load() }}
          evidence={<>
            <div className="execution-evidence-group"><h5>Release and team review</h5><ReleaseArtifact deploymentId={detail.id} /><ReleaseReview deploymentId={detail.id} /></div>
            <div className="execution-evidence-group"><h5>Plan and validation</h5><DeploymentPlanView deploymentId={detail.id} /><ValidationEvidence deploymentId={detail.id} /></div>
            <div className="execution-evidence-group"><h5>Captured SQL</h5><HistoryScripts deploymentId={detail.id} status={detail.status} /></div>
          </>}
          recovery={<><DeploymentSteps deploymentId={detail.id} status={detail.status} initiallyOpen onReconciled={() => { void load(); void api.getDeployment(detail.id).then(next => setDetail(current => current?.id === next.id ? next : current)).catch(exception => setError(errorMessage(exception, 'Could not refresh deployment status.'))) }} /><ExecutionAttempts deploymentId={detail.id} status={detail.status} /></>}
        />}
      </div>
    </div>
  </div>
}

function ExecutionAttempts({deploymentId,status}:{deploymentId:string,status:string}){
  const [open,setOpen]=useState(false)
  const [attempts,setAttempts]=useState<Array<{id:string,state:string,startedAtUtc:string,heartbeatAtUtc:string,finishedAtUtc?:string}>>([])
  const [error,setError]=useState('')
  useEffect(()=>{
    if(!open)return
    let active=true
    async function load(){try{const next=await api.apiFetch(`/api/deployments/${deploymentId}/attempts`);if(active){setAttempts(next);setError('')}}catch(exception){if(active)setError((exception as Error).message)}}
    void load()
    const timer=['Queued','Running'].includes(status)?setInterval(load,3000):undefined
    return ()=>{active=false;if(timer)clearInterval(timer)}
  },[open,deploymentId,status])
  return <section aria-label="Execution attempts"><button className="btn nav-button" aria-expanded={open} onClick={()=>setOpen(value=>!value)}>Execution attempts</button>
    {open && <>{error && <p role="alert">{error}</p>}<div className="history-table-wrap"><table className="table"><thead><tr><th>Attempt</th><th>State</th><th>Started</th><th>Last heartbeat</th><th>Finished</th></tr></thead><tbody>
      {attempts.map((attempt,index)=><tr key={attempt.id}><td title={attempt.id}>{index+1}</td><td>{attempt.state}</td><td>{new Date(attempt.startedAtUtc).toLocaleString()}</td><td>{new Date(attempt.heartbeatAtUtc).toLocaleString()}</td><td>{attempt.finishedAtUtc?new Date(attempt.finishedAtUtc).toLocaleString():'—'}</td></tr>)}
      {!attempts.length && !error && <tr><td colSpan={5}>No execution attempts recorded yet.</td></tr>}
    </tbody></table></div></>}
  </section>
}

function HistoryScripts({ deploymentId, status }: { deploymentId:string, status:string }) {
  const [expanded,setExpanded] = useState(false)
  const [scripts,setScripts] = useState<api.DeploymentScript[]>()
  const [targetFilter,setTargetFilter] = useState('')
  const [error,setError] = useState('')
  const [retry,setRetry] = useState(0)

  useEffect(()=>{
    if (!expanded) return
    let cancelled = false
    async function load() {
      try {
        const items = await api.getDeploymentScripts(deploymentId)
        if (!cancelled) { setScripts(items); setError('') }
      } catch (e) {
        if (!cancelled) setError(errorMessage(e, 'Could not load SQL scripts.'))
      }
    }
    void load()
    const timer = ['Queued', 'Running'].includes(status) ? setInterval(load, 3000) : undefined
    return ()=>{ cancelled = true; if (timer) clearInterval(timer) }
  }, [deploymentId, expanded, status, retry])

  const targets = [...new Map((scripts ?? []).map(s => [s.targetId, s.targetName])).entries()]
    .sort((a,b)=>a[1].localeCompare(b[1]))
  const visibleScripts = scripts?.filter(s => !targetFilter || s.targetId === targetFilter) ?? []

  return <section className="history-scripts" aria-label="Deployment SQL scripts">
    <button className="btn nav-button" aria-expanded={expanded} aria-controls={`history-scripts-${deploymentId}`} onClick={()=>setExpanded(!expanded)}>
      {expanded ? 'Hide SQL scripts' : 'View SQL scripts'}
    </button>
    {expanded && <div id={`history-scripts-${deploymentId}`}>
      <p className="hint">SQL captured when execution was attempted. Check target status and logs for the outcome. Dry runs do not commit changes.</p>
      {error && <p role="alert">{error} <button className="btn nav-button" onClick={()=>setRetry(retry+1)}>Retry scripts</button></p>}
      {!scripts && !error && <p role="status">Loading SQL scripts…</p>}
      {scripts && scripts.length > 0 && <>
        <div className="button-row">
          <label htmlFor={`history-script-target-${deploymentId}`}>Script connection</label>
          <select id={`history-script-target-${deploymentId}`} className="select" value={targetFilter} onChange={e=>setTargetFilter(e.target.value)}>
            <option value="">All connections</option>
            {targets.map(([id,name])=><option key={id} value={id}>{name}</option>)}
          </select>
        </div>
        {visibleScripts.map(script => <details className="history-script" key={script.id}>
          <summary>{script.targetName} · {script.direction} {script.version} · {script.fileName}</summary>
          <pre className="sql-code" aria-label={`SQL for ${script.targetName} ${script.direction} ${script.version}`}><SqlCode sql={script.sql} /></pre>
        </details>)}
      </>}
      {scripts?.length === 0 && <p className="hint">No saved SQL scripts for this deployment. Scripts are saved for new execution attempts; older deployments cannot be reconstructed.</p>}
    </div>}
  </section>
}
