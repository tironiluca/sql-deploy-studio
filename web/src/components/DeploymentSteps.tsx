import { useEffect,useState } from 'react'
import { apiFetch } from '../api'
import { useWorkspacePermission } from '../workspace'

type Step={id:string,targetName:string,version:string,direction:string,state:string,transactionMode:string,scriptHash:string,startedAtUtc:string,finishedAtUtc?:string,message?:string,reviewedBy?:string}
type Journal={steps:Step[],reconciledAtUtc?:string,reconciledBy?:string,reconciliationNotes?:string}

export default function DeploymentSteps({deploymentId,status,onReconciled,initiallyOpen=false}:{deploymentId:string,status:string,onReconciled:()=>void,initiallyOpen?:boolean}){
  const canQuery=useWorkspacePermission('Query'),canDeploy=useWorkspacePermission('Deploy'),canApprove=useWorkspacePermission('Approve')
  const [open,setOpen]=useState(initiallyOpen),[journal,setJournal]=useState<Journal>(),[error,setError]=useState(''),[notes,setNotes]=useState(''),[acknowledge,setAcknowledge]=useState(false),[busy,setBusy]=useState(false)
  async function load(){setJournal(await apiFetch(`/api/deployments/${deploymentId}/steps`))}
  useEffect(()=>{
    if(!open)return
    let active=true
    async function refresh(){try{const data=await apiFetch(`/api/deployments/${deploymentId}/steps`);if(active){setJournal(data);setError('')}}catch(exception){if(active)setError((exception as Error).message)}}
    void refresh();const timer=['Queued','Running'].includes(status)?setInterval(refresh,3000):undefined
    return ()=>{active=false;if(timer)clearInterval(timer)}
  },[open,deploymentId,status])
  const recoverable=['NeedsReconciliation','PartiallyApplied','RollbackFailed'].includes(status)&&!journal?.reconciledAtUtc
  return <section className="deployment-step-journal" aria-label="Migration step journal">
    <button className="btn nav-button" aria-expanded={open} onClick={()=>setOpen(value=>!value)}>Migration step journal</button>
    {open && <>
      <p className="hint">Each step preserves its script hash and outcome. SQL commit receipts are checked during reconciliation. Review captured SQL in View SQL scripts.</p>
      {error && <p role="alert">{error}</p>}
      {!journal&&!error&&<p role="status">Loading migration steps…</p>}
      <div className="history-table-wrap"><table className="table"><thead><tr><th>Connection</th><th>Migration</th><th>Direction</th><th>Outcome</th><th>Mode</th><th>Script hash</th></tr></thead><tbody>
        {journal?.steps.map(step=><tr key={step.id}><td>{step.targetName}</td><td>{step.version}</td><td>{step.direction}</td><td>{step.state}{step.message&&<details><summary>Details</summary><p>{step.message}</p></details>}</td><td>{step.transactionMode}</td><td title={step.scriptHash}><code>{step.scriptHash.slice(0,12)}…</code></td></tr>)}
        {journal&&!journal.steps.length&&<tr><td colSpan={6}>No migration steps recorded. Older runs may have no journal.</td></tr>}
      </tbody></table></div>
      {journal?.reconciledAtUtc&&<p role="status">Reviewed by {journal.reconciledBy} at {new Date(journal.reconciledAtUtc).toLocaleString()}. {journal.reconciliationNotes}</p>}
      {journal&&recoverable&&canQuery&&canDeploy&&canApprove&&<div className="execution-recovery">
        <h4>Reconcile this run</h4><p className="hint">Check SQL receipts and record your review. This action never reruns SQL or advances the pipeline. Use a new reviewed request after database history is reconciled.</p>
        <label>Recovery review notes<textarea className="input" maxLength={4000} value={notes} onChange={event=>setNotes(event.target.value)} disabled={busy}/></label>
        <label className="schema-toggle"><input type="checkbox" checked={acknowledge} onChange={event=>setAcknowledge(event.target.checked)} disabled={busy}/>I inspected unresolved SQL effects and repaired migration history where needed. Record a manual review if no conclusive receipt exists.</label>
        <button className="btn" disabled={busy||!notes.trim()} onClick={async()=>{setBusy(true);setError('');try{await apiFetch(`/api/deployments/${deploymentId}/reconcile`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({notes,acknowledgeUnknown:acknowledge})});await load();onReconciled()}catch(exception){setError((exception as Error).message)}finally{setBusy(false)}}}>{busy?'Checking receipts…':'Check receipts and record review'}</button>
      </div>}
    </>}
  </section>
}
