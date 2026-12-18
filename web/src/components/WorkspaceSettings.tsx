import { useEffect, useState } from 'react'
import { apiFetch } from '../api'
import { hasWorkspacePermission, useWorkspace } from '../workspace'
import EnvironmentPolicySettings from './EnvironmentPolicySettings'
import ProjectGroupSettings from './ProjectGroupSettings'
import OwnershipSettings, { OwnershipReviewAction } from './OwnershipSettings'

const projectRoles = ['Viewer','QueryUser','Deployer','Approver','Administrator']
type AccessKind = 'owner' | 'account' | 'group'

export default function WorkspaceSettings() {
  const {session}=useWorkspace()
  return <WorkspaceSharing key={session.workspaceId} />
}

function WorkspaceSharing() {
  const {session,reload,select}=useWorkspace()
  const [name,setName]=useState('')
  const [kind,setKind]=useState<AccessKind>('owner')
  const [principal,setPrincipal]=useState('')
  const [initialRole,setInitialRole]=useState('Viewer')
  const [created,setCreated]=useState<{name:string,workspaceId:string}>()
  const [user,setUser]=useState('')
  const [role,setRole]=useState('Viewer')
  const [members,setMembers]=useState<Array<{id:string,name:string,permissions:string}>>([])
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const project=session.workspaceId.startsWith('project:')
  const selected=session.workspaces.find(w=>w.id===session.workspaceId)
  const permissions=selected?.permissions ?? ''
  const manage=project && hasWorkspacePermission(permissions,'ManageMembers')
  const canShare=session.directorySharingAvailable!==false
  const canAddMembers=canShare || session.browserSession
  async function loadMembers(){setMembers(await apiFetch('/api/workspace/members'))}
  useEffect(()=>{if(manage)loadMembers().catch(e=>setError(e.message))},[manage])
  async function create(e:React.FormEvent){
    e.preventDefault();setBusy(true);setError('');setCreated(undefined)
    const initialAccess=canShare && kind!=='owner' ? {kind,principal:principal.trim(),role:initialRole} : undefined
    try {
      const result=await apiFetch('/api/workspace/projects',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({name:name.trim(),initialAccess})})
      setName('');setKind('owner');setPrincipal('');setInitialRole('Viewer');setCreated(result)
      await reload()
    }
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
    <p className="hint">Create a separate workspace for your team. My workspace stays private: no connections, credentials, scripts, or history are moved automatically.</p>
    <form onSubmit={create} className="connection-actions" aria-label="Create a shared workspace">
      <label>New project name<input className="input" value={name} maxLength={100} required onChange={e=>setName(e.target.value)}/></label>
      {canShare && <label>Share at creation<select className="select" value={kind} onChange={e=>{setKind(e.target.value as AccessKind);setPrincipal('');setInitialRole('Viewer')}}>
        <option value="owner">Only me for now</option><option value="account">Windows colleague</option><option value="group">AD security group</option>
      </select></label>}
      {canShare && kind!=='owner' && <>
        <label>{kind==='account' ? 'Colleague Windows account' : 'AD security group or SID'}
          <input className="input" value={principal} maxLength={256} required onChange={e=>setPrincipal(e.target.value)}
            placeholder={kind==='account' ? 'DOMAIN\\username' : 'DOMAIN\\Team'} aria-describedby="new-project-access-hint"/>
        </label>
        <label>Initial project role<select className="select" value={initialRole} onChange={e=>setInitialRole(e.target.value)}>
          {projectRoles.map(r=><option key={r}>{r}</option>)}
        </select></label>
      </>}
      <button className="btn" disabled={busy || !name.trim() || (canShare && kind!=='owner' && !principal.trim())}>
        {canShare && kind!=='owner' ? 'Create and share workspace' : 'Create project'}
      </button>
    </form>
    {session.browserSession && <p className="hint">Your SQL Deploy user ID is <code style={{overflowWrap:'anywhere'}}>{session.userId}</code>. Share this ID with a project administrator to join a project.</p>}
    {!canAddMembers && <p className="hint">Active Directory sharing is available in shared Windows hosting, not standalone mode.</p>}
    {canShare && kind!=='owner' && <p id="new-project-access-hint" className="hint">{kind==='account'
      ? 'The colleague must already have signed in once. Use their full Windows sign-in.'
      : 'Only members of this AD security group who can sign in to the app get access.'}</p>}
    {created && <div className="connection-actions"><p role="status">Workspace {created.name} created.</p>
      <button type="button" className="btn nav-button" onClick={()=>select(created.workspaceId)}>Open {created.name}</button></div>}
    {project && canAddMembers && !manage && <p className="hint">Ask a project administrator to manage access to {selected?.name}.</p>}
    {manage && canAddMembers && <><h4>Project members</h4><p className="hint">{session.browserSession ? 'Ask your colleague for the user ID shown in their workspace settings.' : 'A colleague must sign in once before you can add their Windows account.'}</p>
      <form onSubmit={saveMember} className="connection-actions"><label>{session.browserSession ? 'SQL Deploy user ID' : 'Windows account'}<input className="input" value={user} onChange={e=>setUser(e.target.value)} placeholder={session.browserSession ? 'User ID' : 'DOMAIN\\user'}/></label>
        <label>Project role<select className="select" value={role} onChange={e=>setRole(e.target.value)}>{projectRoles.map(r=><option key={r}>{r}</option>)}</select></label>
        <button className="btn" disabled={busy || !user.trim()}>Save member</button></form>
      <table className="table"><thead><tr><th>Account</th><th>Permissions</th><th>Action</th></tr></thead><tbody>{members.map(member=><tr key={member.id}><td>{member.name}</td><td>{member.permissions}</td><td><OwnershipReviewAction label="Review member removal" request={{action:'RemoveMember',userId:member.id}} onApplied={loadMembers}/></td></tr>)}</tbody></table></>}
    {manage && <>{canShare && <ProjectGroupSettings/>}<EnvironmentPolicySettings allowGroups={canShare}/></>}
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
