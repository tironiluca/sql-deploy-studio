import {useEffect,useState} from 'react'
import {apiFetch,listSqlServerTargets,type Target} from '../api'
import {useWorkspace,useWorkspacePermission} from '../workspace'

type Identity={id:string,name:string,serviceUserId:string,permissions:string,targetIds:string[],expiresAtUtc:string,disabled:boolean,revision:string}
export default function AutomationSettings() {
  const {session}=useWorkspace();const manage=useWorkspacePermission('ManageMembers')&&session.workspaceId.startsWith('project:')
  const [identities,setIdentities]=useState<Identity[]>([]),[targets,setTargets]=useState<Target[]>([]),[selected,setSelected]=useState<string[]>([]),[name,setName]=useState(''),[deploy,setDeploy]=useState(false),[days,setDays]=useState(30),[token,setToken]=useState(''),[busy,setBusy]=useState(false),[error,setError]=useState('')
  async function load(){const [identities,targets]=await Promise.all([apiFetch('/api/automation/identities'),listSqlServerTargets()]);setIdentities(Array.isArray(identities)?identities:[]);setTargets(targets)}
  useEffect(()=>{if(manage)load().catch(e=>setError(e.message))},[manage])
  async function act(action:'create'|'state'|'rotate',identity?:Identity){setBusy(true);setError('');setToken('');try {
    const expiresAtUtc=new Date(Date.now()+days*86400000).toISOString()
    const result=await apiFetch(action==='create'?'/api/automation/identities':`/api/automation/identities/${identity!.id}/${action}`,{method:action==='state'?'PUT':'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(action==='create'?{name,targetIds:selected,permissions:deploy?'View, Query, Deploy':'View, Query',expiresAtUtc}:action==='state'?{revision:identity!.revision,disabled:!identity!.disabled}:{revision:identity!.revision,expiresAtUtc})})
    if(result.token)setToken(result.token);await load()
  }catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  if(!manage)return <p className="hint">Select a project you administer to manage scoped CI service identities.</p>
  return <section className="settings-section" aria-label="CI service identities"><h3>CI service identities</h3><p className="hint">Each identity is limited to this project and the selected targets. Use authorized service credential profiles with explicit environment grants. Tokens cannot approve, manage members or browse another workspace.</p>
    <label>Service identity name<input className="input" value={name} maxLength={100} onChange={e=>setName(e.target.value)}/></label><label>Token lifetime (days)<input className="input" type="number" value={days} min={1} max={365} onChange={e=>setDays(Math.max(1,Math.min(365,Number(e.target.value)||1)))}/></label>
    <label className="schema-toggle"><input type="checkbox" checked={deploy} onChange={e=>setDeploy(e.target.checked)}/>Allow release/plan/deployment submission</label>
    <fieldset><legend>Authorized targets</legend>{targets.map(target=><label key={target.id} className="schema-toggle"><input type="checkbox" checked={selected.includes(target.id)} onChange={e=>setSelected(e.target.checked?[...selected,target.id]:selected.filter(id=>id!==target.id))}/>{target.name}</label>)}</fieldset>
    <button className="btn" disabled={busy || !name.trim() || !selected.length} onClick={()=>act('create')}>Create scoped service identity</button>
    {token&&<div role="status"><p>Copy this token into your CI secret store now. It is shown only once.</p><textarea className="textarea" aria-label="New service token" readOnly value={token}/><button className="btn nav-button" onClick={()=>setToken('')}>Dismiss token</button></div>}
    {identities.map(identity=><div key={identity.id}><h4>{identity.name}</h4><p>{identity.disabled?'Disabled':Date.parse(identity.expiresAtUtc)<Date.now()?'Expired':'Enabled'} · {identity.permissions} · expires {new Date(identity.expiresAtUtc).toLocaleString()}</p><p className="hint">Service user ID for environment grants: {identity.serviceUserId}</p><button className="btn nav-button" disabled={busy} onClick={()=>act('state',identity)}>{identity.disabled?'Enable identity':'Disable identity'}</button><button className="btn nav-button" disabled={busy} onClick={()=>act('rotate',identity)}>Rotate service token</button></div>)}
    {error&&<p role="alert">{error}</p>}
  </section>
}
