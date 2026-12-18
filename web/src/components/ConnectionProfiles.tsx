import { HeaderColorPicker } from './ConnectionContext'
import { useEffect, useState } from 'react'
import { apiFetch, type Target } from '../api'
import { useWorkspace } from '../workspace'
import ConnectionStringEditor from './ConnectionStringEditor'

type Profile={lastSuccessfulTestAtUtc?:string|null,rotatedAtUtc?:string|null,expiresAtUtc?:string|null,headerColor?:string|null,serverAlias?:string|null,id:string,name:string,purpose:string,isService:boolean,allowBackgroundUse:boolean,disabled:boolean,revision:string}
export default function ConnectionProfiles({target,onShared}:{target:Target,onShared:()=>void}) {
  const {session}=useWorkspace()
  const sqlServer=(target.engine ?? 'sqlserver')==='sqlserver'
  const [profiles,setProfiles]=useState<Profile[]>([])
  const [id,setId]=useState('')
  const [expiry,setExpiry]=useState('')
  const [headerColor,setHeaderColor]=useState('')
  const [serverAlias,setServerAlias]=useState('')
  const [name,setName]=useState('My credentials')
  const [purpose,setPurpose]=useState('ReadWrite')
  const [connection,setConnection]=useState('')
  const [service,setService]=useState(false)
  const [background,setBackground]=useState(false)
  const [disabled,setDisabled]=useState(false)
  const [project,setProject]=useState('')
  const [legacyDestinations,setLegacyDestinations]=useState<Array<{id:string,name:string}>>([])
  const [legacyDestination,setLegacyDestination]=useState('')
  const [error,setError]=useState('')
  const [message,setMessage]=useState('')
  const [busy,setBusy]=useState(false)
  const selected=profiles.find(p=>p.id===id)
  async function load(){setProfiles(await apiFetch(`/api/workspace/profiles/${target.id}`))}
  useEffect(()=>{load().catch(e=>setError(e.message))},[target.id])
  useEffect(()=>{
    if(session.workspaceId==='legacy' && session.isAdministrator)Promise.all([apiFetch('/api/workspace/users'),apiFetch('/api/workspace/projects')]).then(([users,projects])=>setLegacyDestinations([
      ...users.filter((u:any)=>!u.disabled).map((u:any)=>({id:'user:'+u.id,name:'User · '+u.displayName})),
      ...projects.map((p:any)=>({id:'project:'+p.id,name:'Project · '+p.name})),
    ])).catch(e=>setError(e.message))
  },[session.workspaceId,session.isAdministrator])
  function choose(value:string){setId(value);const p=profiles.find(p=>p.id===value);setName(p?.name ?? 'My credentials');setPurpose(p?.purpose ?? 'ReadWrite');setService(p?.isService ?? false);setBackground(p?.allowBackgroundUse ?? false);setDisabled(p?.disabled ?? false);setConnection('');setHeaderColor(p?.headerColor ?? '');setServerAlias(p?.serverAlias ?? '');setExpiry(p?.expiresAtUtc ? new Date(new Date(p.expiresAtUtc).getTime()-new Date(p.expiresAtUtc).getTimezoneOffset()*60000).toISOString().slice(0,16):'')}
  async function save(e:React.FormEvent){
    e.preventDefault();setBusy(true);setError('');setMessage('')
    try{await apiFetch(`/api/workspace/profiles/${target.id}`,{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({id:id || null,headerColor,serverAlias:serverAlias.trim(),expiresAtUtc:expiry?new Date(expiry).toISOString():null,name,purpose,connectionString:connection || null,isService:service,allowBackgroundUse:background,disabled,revision:selected?.revision})});setConnection('');await load();setMessage('Credential profile saved. Existing deployment requests must be reviewed again after a credential change.')}
    catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  return <section className="connection-profiles"><h4>Credentials for {target.name}</h4><p className="hint">Personal credentials are available only to you. Project service credentials can be used by members whose role permits the operation.</p>
    <form onSubmit={save}><label>Credential profile<select className="select" value={id} onChange={e=>choose(e.target.value)}><option value="">New profile</option>{profiles.map(p=><option key={p.id} value={p.id}>{p.name}{p.isService ? ' (project service)':' (personal)'}</option>)}</select></label>
      <div className="connection-form"><label>Profile name<input className="input" value={name} onChange={e=>setName(e.target.value)} required/></label>
        <label>Credential purpose<select className="select" value={purpose} onChange={e=>setPurpose(e.target.value)}><option value="ReadOnly">{sqlServer ? 'Read only' : 'Connection test only'}</option><option value="ReadWrite">{sqlServer ? 'Read and deploy' : 'Run native SQL'}</option></select></label>
        <ConnectionStringEditor engine={target.engine} key={target.id+id} label="Replacement connection string" value={connection} onChange={setConnection} required={!id} disabled={busy} placeholder={id ? 'Leave blank to keep the secret':target.engine === 'postgresql' ? 'Host=…;Username=…;Password=…' : 'Server=…;Database=…;…'}/></div>
      <label>Credential expiry (optional)<input className="input" type="datetime-local" value={expiry} onChange={e=>setExpiry(e.target.value)}/></label>
      {selected && <p className="hint">Last rotation: {selected.rotatedAtUtc ? new Date(selected.rotatedAtUtc).toLocaleString():'Unknown'} · Last successful test: {selected.lastSuccessfulTestAtUtc ? new Date(selected.lastSuccessfulTestAtUtc).toLocaleString():'Not recorded'} · Expiry: {selected.expiresAtUtc ? new Date(selected.expiresAtUtc).toLocaleString():'Not declared'}</p>}
      {id && <button type="button" className="btn nav-button" disabled={busy} onClick={async()=>{setBusy(true);setError('');try{await apiFetch(`/api/targets/${target.id}/test?profileId=${id}`,{method:'POST'});await load();setMessage('Selected credential tested successfully.')}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>Test selected credential</button>}
      <label>Server name (optional)<input className="input" value={serverAlias} maxLength={100} placeholder="e.g. Production SQL" disabled={busy} onChange={e=>setServerAlias(e.target.value)}/></label>
      <p className="hint">Names this server when grouping by server. Connections on the same server share it.</p>
      <HeaderColorPicker value={headerColor} onChange={setHeaderColor}/>
      {!session.workspaceId.startsWith('user:') && <label className="schema-toggle"><input type="checkbox" checked={service} disabled={!!id} onChange={e=>setService(e.target.checked)}/>Project service credentials</label>}
      {sqlServer && <label className="schema-toggle"><input type="checkbox" checked={background} onChange={e=>setBackground(e.target.checked)}/>Allow background deployment and scheduled use</label>}
      <label className="schema-toggle"><input type="checkbox" checked={disabled} onChange={e=>setDisabled(e.target.checked)}/>Disable this profile</label>
      <button className="btn" disabled={busy}>Save credential profile</button>
    </form>
    {session.workspaceId.startsWith('user:') && <div><h4>Share connection with a project</h4><p className="hint">Moves this connection into the project. Your credentials stay personal, and earlier private history stays private.</p><select className="select" aria-label="Destination project" value={project} onChange={e=>setProject(e.target.value)}><option value="">Choose a project</option>{session.workspaces.filter(w=>w.id.startsWith('project:')).map(w=><option key={w.id} value={w.id.slice(8)}>{w.name}</option>)}</select><button className="btn" disabled={busy || !project} onClick={async()=>{setBusy(true);setError('');try{await apiFetch(`/api/workspace/connections/${target.id}/share`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({projectId:project,revision:target.revision})});onShared()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>Share connection</button></div>}
    {error && <p role="alert" className="error-message">{error}</p>}{message && <p role="status">{message}</p>}
    {session.workspaceId==='legacy' && session.isAdministrator && <div><h4>Assign legacy connection</h4><p className="hint">Move this connection to a user or project. Its earlier history stays in Legacy workspace. Background use requires a new grant.</p><select className="select" aria-label="Legacy connection owner" value={legacyDestination} onChange={e=>setLegacyDestination(e.target.value)}><option value="">Choose a destination</option>{legacyDestinations.map(d=><option key={d.id} value={d.id}>{d.name}</option>)}</select><button className="btn" disabled={busy||!legacyDestination} onClick={async()=>{setBusy(true);setError('');try{await apiFetch(`/api/workspace/legacy/connections/${target.id}/assign`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({workspaceId:legacyDestination,revision:target.revision})});onShared()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>Assign connection</button></div>}
  </section>
}
