import { useEffect, useState } from 'react'
import { apiFetch } from '../api'
import { useWorkspace } from '../workspace'
import EnvironmentPolicySettings from './EnvironmentPolicySettings'
import ProjectGroupSettings from './ProjectGroupSettings'
import OwnershipSettings, { OwnershipReviewAction } from './OwnershipSettings'

export default function WorkspaceSettings() {
  const {session,reload}=useWorkspace()
  const [name,setName]=useState('')
  const [user,setUser]=useState('')
  const [role,setRole]=useState('Viewer')
  const [members,setMembers]=useState<Array<{id:string,name:string,permissions:string}>>([])
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const project=session.workspaceId.startsWith('project:')
  const permissions=session.workspaces.find(w=>w.id===session.workspaceId)?.permissions ?? ''
  const manage=project && (permissions==='All' || permissions.includes('ManageMembers'))
  async function loadMembers(){setMembers(await apiFetch('/api/workspace/members'))}
  useEffect(()=>{if(manage)loadMembers().catch(e=>setError(e.message))},[manage])
  async function create(e:React.FormEvent){
    e.preventDefault();setBusy(true);setError('')
    try{await apiFetch('/api/workspace/projects',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({name})});setName('');await reload()}
    catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  async function saveMember(e:React.FormEvent){
    e.preventDefault();setBusy(true);setError('')
    try{await apiFetch('/api/workspace/members',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({userName:user,role})});setUser('');await loadMembers()}
    catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  async function migrateLegacy(destroy:boolean){
    setBusy(true);setError('')
    try{await apiFetch(destroy?'/api/workspace/legacy':'/api/workspace/legacy/import',{method:destroy?'DELETE':'POST'});await reload()}
    catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  return <section className="settings-section"><h3>Projects and sharing</h3>
    <p className="hint">Personal connections stay in My workspace. Select a project to work with its shared connections and scripts.</p>
    <form onSubmit={create} className="connection-actions"><label>New project name<input className="input" value={name} maxLength={100} onChange={e=>setName(e.target.value)}/></label><button className="btn" disabled={busy || !name.trim()}>Create project</button></form>
    {manage && <><h4>Project members</h4><p className="hint">A colleague must sign in once before you can add their Windows account.</p>
      <form onSubmit={saveMember} className="connection-actions"><label>Windows account<input className="input" value={user} onChange={e=>setUser(e.target.value)} placeholder="DOMAIN\user"/></label>
        <label>Project role<select className="select" value={role} onChange={e=>setRole(e.target.value)}>{['Viewer','QueryUser','Deployer','Approver','Administrator'].map(r=><option key={r}>{r}</option>)}</select></label>
        <button className="btn" disabled={busy || !user.trim()}>Save member</button></form>
      <table className="table"><thead><tr><th>Account</th><th>Permissions</th><th>Action</th></tr></thead><tbody>{members.map(member=><tr key={member.id}><td>{member.name}</td><td>{member.permissions}</td><td><OwnershipReviewAction label="Review member removal" request={{action:'RemoveMember',userId:member.id}} onApplied={loadMembers}/></td></tr>)}</tbody></table></>}
    {manage && <><ProjectGroupSettings/><EnvironmentPolicySettings/></>}
    {(permissions==='All' || session.isAdministrator) && <OwnershipSettings members={members}/>}
    {session.canMigrateLegacy && <><h4>Legacy workspace</h4>
      {session.legacyDestroyed ? <p role="status">Legacy workspace was removed. Its imported contents are in My workspace.</p>
        : session.workspaceId !== `user:${session.userId}` ? <p className="hint">Select My workspace to import and remove Legacy workspace.</p>
        : <><p className="hint">Import Legacy connections, credentials, history, saved queries, Git Sync tasks, and SQL files into My workspace. Finish outstanding deployments and pause Git Sync first. Imported credentials require a new background-use grant. Legacy closes for changes after import.</p>
          <div className="connection-actions"><button className="btn" disabled={busy || session.legacyImported} onClick={()=>migrateLegacy(false)}>Import Legacy workspace</button>
            <button className="btn" disabled={busy || !session.legacyImported} onClick={()=>migrateLegacy(true)}>Destroy Legacy workspace</button></div>
          {session.legacyImported && <p role="status">Import complete. Destroy Legacy workspace removes its empty workspace and original SQL files after verifying the imported copies.</p>}</>}
    </>}
    {error && <p role="alert" className="error-message">{error}</p>}
  </section>
}
