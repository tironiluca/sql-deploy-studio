import { useEffect, useState } from 'react'
import { apiFetch, listTargets, type Target } from '../api'
import { useWorkspace } from '../workspace'

type Request={action:string,destinationWorkspace?:string,targetIds?:string[],queryIds?:string[],snapshotIds?:string[],userId?:string,successorUserId?:string}
type Impact={id:string,fingerprint:string,expiresAtUtc:string,counts:Record<string,number>,blockers:string[],warnings:string[]}
export function OwnershipReviewAction({request,label,onApplied}:{request:Request,label:string,onApplied:()=>void|Promise<void>}) {
  const signature=JSON.stringify(request)
  const [preview,setPreview]=useState<{signature:string,impact:Impact}>(),[busy,setBusy]=useState(false),[error,setError]=useState(''),[done,setDone]=useState(false)
  const impact=preview?.signature===signature?preview.impact:undefined
  async function act(apply:boolean) {
    setBusy(true);setError('');setDone(false)
    try {
      if(apply && impact){await apiFetch(`/api/ownership/${impact.id}/apply`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({fingerprint:impact.fingerprint})});setPreview(undefined);setDone(true);await onApplied()}
      else setPreview({signature,impact:await apiFetch('/api/ownership/preview',{method:'POST',headers:{'Content-Type':'application/json'},body:signature})})
    } catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  return <div className="ownership-action"><button className="btn nav-button" disabled={busy} onClick={()=>act(false)}>{label}</button>
    {impact && <section aria-label="Ownership impact review" className="card"><h4>Review {request.action}</h4><p className="hint">Review expires {new Date(impact.expiresAtUtc).toLocaleTimeString()}. Changed resources require a fresh review.</p>
      <dl>{Object.entries(impact.counts).map(([key,count])=><div key={key}><dt>{key}</dt><dd>{count}</dd></div>)}</dl>
      {impact.warnings.map(warning=><p key={warning}>{warning}</p>)}{impact.blockers.map(blocker=><p role="alert" key={blocker}>{blocker}</p>)}
      <button className="btn" disabled={busy || !!impact.blockers.length} onClick={()=>act(true)}>Confirm reviewed action</button><button className="btn nav-button" disabled={busy} onClick={()=>setPreview(undefined)}>Dismiss review</button>
    </section>}{error && <p role="alert">{error}</p>}{done && <p role="status">Reviewed action completed.</p>}
  </div>
}

export default function OwnershipSettings({members=[]}:{members?:{id:string,name:string}[]}) {
  const {session,reload}=useWorkspace()
  const [targets,setTargets]=useState<Target[]>([]),[queries,setQueries]=useState<{id:string,name:string}[]>([]),[snapshots,setSnapshots]=useState<{id:string,sourceTargetName:string}[]>([])
  const [selected,setSelected]=useState<string[]>([]),[queryIds,setQueryIds]=useState<string[]>([]),[snapshotIds,setSnapshotIds]=useState<string[]>([])
  const [destination,setDestination]=useState(''),[users,setUsers]=useState<{id:string,displayName:string,disabled:boolean}[]>([]),[userId,setUserId]=useState(''),[successor,setSuccessor]=useState(''),[error,setError]=useState('')
  const permission=session.workspaces.find(w=>w.id===session.workspaceId)?.permissions
  const administer=permission==='All'
  async function load(){if(administer){const [t,q,s]=await Promise.all([listTargets(),apiFetch('/api/account/queries'),apiFetch('/api/schema-snapshots')]);setTargets(t);setQueries(q);setSnapshots(s)}}
  useEffect(()=>{load().catch(e=>setError(e.message));if(session.isAdministrator)apiFetch('/api/workspace/users').then(setUsers).catch(e=>setError(e.message))},[])
  function toggle(values:string[],value:string){return values.includes(value)?values.filter(v=>v!==value):[...values,value]}
  return <section className="settings-section"><h3>Ownership and offboarding</h3>
    {administer && <><p className="hint">Transfer selected resources to another owner or an administered project. Credentials require new grants after transfer. Historical deployment records stay in their original workspace.</p>
      <label>Destination workspace<select className="select" aria-label="Transfer destination" value={destination} onChange={e=>setDestination(e.target.value)}><option value="">Choose…</option>{session.workspaces.filter(w=>w.id!==session.workspaceId && w.permissions==='All').map(w=><option key={w.id} value={w.id}>{w.name}</option>)}{users.filter(u=>!u.disabled && `user:${u.id}`!==session.workspaceId && u.id!==session.userId).map(u=><option key={u.id} value={`user:${u.id}`}>{u.displayName} — personal workspace</option>)}</select></label>
      <fieldset><legend>Resources to transfer</legend>{targets.map(t=><label className="schema-toggle" key={t.id}><input type="checkbox" checked={selected.includes(t.id)} onChange={()=>setSelected(toggle(selected,t.id))}/>Connection: {t.name}</label>)}{queries.map(q=><label className="schema-toggle" key={q.id}><input type="checkbox" checked={queryIds.includes(q.id)} onChange={()=>setQueryIds(toggle(queryIds,q.id))}/>Query/snippet: {q.name}</label>)}{snapshots.map(s=><label className="schema-toggle" key={s.id}><input type="checkbox" checked={snapshotIds.includes(s.id)} onChange={()=>setSnapshotIds(toggle(snapshotIds,s.id))}/>Snapshot: {s.sourceTargetName}</label>)}</fieldset>
      {destination && selected.length+queryIds.length+snapshotIds.length>0 && <OwnershipReviewAction label="Review ownership transfer" request={{action:'Transfer',destinationWorkspace:destination,targetIds:selected,queryIds,snapshotIds}} onApplied={async()=>{setSelected([]);setQueryIds([]);setSnapshotIds([]);await load()}}/>}
    </>}
    {administer && members.length>0 && <><h4>Transfer project administration</h4><p className="hint">Promote an existing member and remove your direct membership in one reviewed action. Directory group grants remain independent.</p><label>Successor<select className="select" aria-label="Project successor" value={successor} onChange={e=>setSuccessor(e.target.value)}><option value="">Choose…</option>{members.filter(m=>m.id!==session.userId).map(m=><option key={m.id} value={m.id}>{m.name}</option>)}</select></label>{successor && <OwnershipReviewAction label="Review administration transfer" request={{action:'RemoveMember',userId:session.userId,successorUserId:successor}} onApplied={reload}/>}</>}
    {session.isAdministrator && <><h4>Disable an account after review</h4><label>Account<select className="select" aria-label="Offboarding account" value={userId} onChange={e=>setUserId(e.target.value)}><option value="">Choose…</option>{users.filter(u=>u.id!==session.userId && !u.disabled).map(u=><option key={u.id} value={u.id}>{u.displayName}</option>)}</select></label>{userId && <OwnershipReviewAction label="Review account offboarding" request={{action:'OffboardUser',userId}} onApplied={async()=>{setUserId('');setUsers(await apiFetch('/api/workspace/users'))}}/>}</>}
    {error && <p role="alert">{error}</p>}
  </section>
}
