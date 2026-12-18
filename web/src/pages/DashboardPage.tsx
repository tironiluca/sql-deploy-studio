import {useEffect,useState} from 'react'
import {apiFetch} from '../api'
import {useWorkspace,useWorkspacePermission} from '../workspace'
import OperationsPanel from '../components/OperationsPanel'
import DashboardScopeView from '../components/DashboardScopeView'
import type {DashboardScope as Scope} from '../dashboardStats'
import '../styles/dashboard.css'

export default function DashboardPage(){
  const {session,select}=useWorkspace(),query=useWorkspacePermission('Query')
  const [all,setAll]=useState(false),[scopes,setScopes]=useState<Scope[]>([]),[truncated,setTruncated]=useState(false),[busy,setBusy]=useState(false),[error,setError]=useState(''),[probeTarget,setProbeTarget]=useState(''),[probeProfile,setProbeProfile]=useState(''),[probeResult,setProbeResult]=useState('')
  async function load(){const result=await apiFetch(`/api/dashboard?allWorkspaces=${all}`);setScopes(result.workspaces ?? []);setTruncated(!!result.truncated)}
  useEffect(()=>{let active=true;setBusy(true);setError('');load().catch(e=>{if(active)setError(e.message)}).finally(()=>{if(active)setBusy(false)});return()=>{active=false}},[all])
  async function refresh(){setBusy(true);setError('');try{await load()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  async function open(scope:Scope,page:string){try{if(scope.workspaceId!==session.workspaceId)await select(scope.workspaceId);window.location.hash=page}catch(e){setError((e as Error).message)}}
  async function probe(){setBusy(true);setError('');try{const result=await apiFetch('/api/dashboard/probes',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({targetId:probeTarget,profileId:probeProfile})});setProbeResult(`${result.status} · ${result.durationMs} ms`);await load()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  const current=scopes.find(scope=>scope.workspaceId===session.workspaceId),connection=current?.connections.find(t=>t.id===probeTarget)
  return <section className="card"><h2>Dashboard</h2><p className="hint">Review the current workspace or consolidate workspaces you can access. Statuses come from stored records; loading this page never probes a database. Health checks are optional and use an explicitly selected profile.</p><div className="button-row"><label><input type="checkbox" checked={all} disabled={busy} onChange={e=>setAll(e.target.checked)}/>All my workspaces</label><button className="btn" disabled={busy} onClick={refresh}>Refresh dashboard</button></div>
    {error&&<p role="alert">{error}</p>}{busy&&<p role="status">Loading dashboard…</p>}{truncated&&<p>Showing the first 20 authorized workspaces. Select another workspace for its complete dashboard.</p>}
    {query&&<details className="template-panel"><summary>Optional connection health probe</summary><section aria-label="Optional connection health probe"><p className="hint">Probes run only when requested. AuthenticationFailed, PermissionDenied and DatabaseOrPermissionUnavailable do not establish a database outage. Stored results become stale after 15 minutes or a profile/connection revision change.</p><label>Probe connection<select className="select" aria-label="Probe connection" value={probeTarget} onChange={e=>{setProbeTarget(e.target.value);setProbeProfile('');setProbeResult('')}}><option value="">Choose…</option>{current?.connections.map(t=><option key={t.id} value={t.id}>{t.name}</option>)}</select></label><label>Probe credential profile<select className="select" aria-label="Probe credential profile" value={probeProfile} onChange={e=>setProbeProfile(e.target.value)}><option value="">Choose an authorized profile…</option>{connection?.profiles.map(p=><option key={p.id} value={p.id}>{p.name}</option>)}</select></label><button className="btn" disabled={busy||!probeTarget||!probeProfile} onClick={probe}>Run optional health probe</button>{probeResult&&<p role="status">{probeResult}</p>}</section></details>}
    {query&&<OperationsPanel/>}
    {scopes.map(scope=><DashboardScopeView key={scope.workspaceId} scope={scope} onOpen={page=>open(scope,page)}/>)}
  </section>
}
