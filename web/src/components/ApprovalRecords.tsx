import { useState } from 'react'
import { apiFetch } from '../api'

type Approval={id:string,userName:string,environments:string[],approvedAtUtc:string,expiresAtUtc:string}
export default function ApprovalRecords({deploymentId}:{deploymentId:string}) {
  const [rows,setRows]=useState<Approval[]>(),[error,setError]=useState(''),[busy,setBusy]=useState(false)
  async function load(){setBusy(true);setError('');try{setRows(await apiFetch(`/api/deployments/${deploymentId}/approvals`))}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  return <section aria-label="Recorded approvals"><button className="btn nav-button" disabled={busy} onClick={()=>void load()}>View recorded approvals</button>{error && <p role="alert">{error}</p>}
    {rows && (!rows.length?<p>No approvals recorded.</p>:<ul>{rows.map(row=><li key={row.id}>{row.userName} · {row.environments.map(environment=>environment || 'Unassigned').join(', ')} · Approved {new Date(row.approvedAtUtc).toLocaleString()} · Expires {new Date(row.expiresAtUtc).toLocaleString()}</li>)}</ul>)}
  </section>
}
