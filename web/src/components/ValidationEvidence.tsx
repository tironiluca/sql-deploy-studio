import { useState } from 'react'
import { apiFetch } from '../api'

type Evidence={id:string,releaseId:string,planId:string,attemptId?:string,targetId:string,targetName?:string,assertionId:string,phase:string,status:string,evidence:string,truncated:boolean,createdAtUtc:string}

export default function ValidationEvidence({deploymentId}:{deploymentId:string}) {
  const [rows,setRows]=useState<Evidence[]>()
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  async function load(){setBusy(true);setError('');try{setRows(await apiFetch(`/api/deployments/${deploymentId}/validation`))}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  return <section aria-label="Validation evidence"><button className="btn nav-button" disabled={busy} onClick={()=>void load()}>View validation evidence</button>
    {error && <p role="alert">{error}</p>}
    {rows && (!rows.length?<p>No validation results recorded.</p>:<><p className="hint">Failed checks stop promotion. Review committed steps before submitting a new rollback or remediation request.</p>
      {rows.map(row=><details key={row.id}><summary>{row.targetName ?? row.targetId} · {row.phase} · {row.assertionId} · {row.status}{row.truncated?' · Truncated evidence':''}</summary>
        <p style={{whiteSpace:'pre-wrap',overflowWrap:'anywhere'}}>{row.evidence}</p>
        <p className="hint" style={{overflowWrap:'anywhere'}}>Connection {row.targetId} · Release {row.releaseId} · Plan {row.planId} · Attempt {row.attemptId ?? 'Unavailable'} · {new Date(row.createdAtUtc).toLocaleString()}</p>
      </details>)}</>)}
  </section>
}
