import {useEffect,useState} from 'react'
import * as api from '../api'
import {useWorkspacePermission} from '../workspace'

const kinds=['*','ApprovalRequested','DeploymentScheduled','DeploymentFinished','DeploymentRejected','DeploymentCancelled','SchemaPollingFailed','OutOfBandChange']
type Subscription={id:string,kind:string,channel:string,enabled:boolean,revision:string}
type Item={id:string,status:string,channel:string,readAtUtc?:string,createdAtUtc:string,payload:{title:string,message:string},attempts:{number:number,outcome:string}[]}

export default function ScopedInbox(){
  const allowed=useWorkspacePermission('Query'),[subscriptions,setSubscriptions]=useState<Subscription[]>([]),[items,setItems]=useState<Item[]>([]),[kind,setKind]=useState('*'),[channel,setChannel]=useState('Inbox'),[destination,setDestination]=useState(''),[busy,setBusy]=useState(false),[error,setError]=useState(''),[truncated,setTruncated]=useState(false)
  async function refresh(){const [subs,result]=await Promise.all([api.apiFetch('/api/inbox/subscriptions'),api.apiFetch('/api/inbox')]);setSubscriptions(Array.isArray(subs)?subs:[]);setItems(result.items ?? []);setTruncated(!!result.truncated)}
  useEffect(()=>{if(!allowed)return;let active=true;const load=()=>refresh().catch(e=>{if(active)setError(e.message)});void load();const timer=setInterval(load,10000);return()=>{active=false;clearInterval(timer)}},[allowed])
  async function run(action:()=>Promise<unknown>){setBusy(true);setError('');try{await action();await refresh()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  if(!allowed)return <p className="hint">Workspace inbox and subscriptions require Query permission.</p>
  return <section aria-label="Workspace inbox"><h3>Your workspace inbox</h3><p className="hint">Subscribe separately in each personal or project workspace. Delivery and reads recheck current resource and environment access. External messages contain event kind, resource ID and state only. Email uses the host SMTP service; webhook hosts must be allowed by the server.</p>
    <label>Subscription events<select className="select" value={kind} onChange={e=>setKind(e.target.value)}>{kinds.map(k=><option key={k} value={k}>{k==='*'?'All supported events':k}</option>)}</select></label><label>Delivery channel<select className="select" value={channel} onChange={e=>{setChannel(e.target.value);setDestination('')}}>{['Inbox','Email','Webhook'].map(c=><option key={c}>{c}</option>)}</select></label>
    {channel!=='Inbox'&&<label>Private notification destination<input className="input" type={channel==='Webhook'?'password':'email'} autoComplete="off" value={destination} onChange={e=>setDestination(e.target.value)}/></label>}
    <button className="btn" disabled={busy||channel!=='Inbox'&&!destination} onClick={()=>run(async()=>{await api.apiFetch('/api/inbox/subscriptions',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({kind,channel,destination:channel==='Inbox'?undefined:destination})});setDestination('')})}>Add workspace subscription</button>
    <ul>{subscriptions.map(s=><li key={s.id}>{s.kind==='*'?'All supported events':s.kind} · {s.channel} · {s.enabled?'Enabled':'Disabled'} <button className="btn nav-button" disabled={busy} onClick={()=>run(()=>api.apiFetch(`/api/inbox/subscriptions/${s.id}`,{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({...s,enabled:!s.enabled})}))}>{s.enabled?'Disable':'Enable'} subscription</button></li>)}</ul>
    <button className="btn nav-button" disabled={busy} onClick={()=>run(async()=>{})}>Refresh inbox</button>{error&&<p role="alert">{error}</p>}
    <ul>{items.map(item=><li key={item.id}><strong>{item.payload.title}</strong> · {item.status} · {item.channel} · {new Date(item.createdAtUtc).toLocaleString()}<p>{item.payload.message}</p>{!item.readAtUtc&&<button className="btn nav-button" disabled={busy} onClick={()=>run(()=>api.apiFetch(`/api/inbox/${item.id}/read`,{method:'POST'}))}>Mark read</button>}{item.status==='Failed'&&<button className="btn nav-button" disabled={busy} onClick={()=>run(()=>api.apiFetch(`/api/inbox/${item.id}/retry`,{method:'POST'}))}>Retry failed delivery</button>}{!!item.attempts.length&&<details><summary>Delivery attempts</summary><ul>{item.attempts.map(a=><li key={a.number}>Attempt {a.number}: {a.outcome}</li>)}</ul></details>}</li>)}</ul>{!items.length&&<p>No visible notifications in this workspace.</p>}{truncated&&<p>Inbox shows at most 200 recent deliveries.</p>}
  </section>
}
