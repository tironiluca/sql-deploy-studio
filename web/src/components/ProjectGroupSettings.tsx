import { useEffect,useState } from 'react'
import { apiFetch } from '../api'

type Group={groupSid:string,groupName:string,permissions:string,revision:string}
const roles=['Viewer','QueryUser','Deployer','Approver','Administrator']
export default function ProjectGroupSettings() {
  const [groups,setGroups]=useState<Group[]>([]),[group,setGroup]=useState(''),[role,setRole]=useState('QueryUser'),[revision,setRevision]=useState<string>()
  const [busy,setBusy]=useState(false),[error,setError]=useState(''),[notice,setNotice]=useState('')
  async function load(){setGroups(await apiFetch('/api/project-groups'))}
  useEffect(()=>{load().catch(e=>setError(e.message))},[])
  async function save(event:React.FormEvent){event.preventDefault();setBusy(true);setError('');setNotice('');try{await apiFetch('/api/project-groups',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({group,role,revision})});setGroup('');setRevision(undefined);await load();window.dispatchEvent(new Event('project-groups-changed'));setNotice('Group mapping saved. Membership and environment actions are checked again on later requests and jobs.')}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  async function remove(row:Group){setBusy(true);setError('');try{await apiFetch(`/api/project-groups/${encodeURIComponent(row.groupSid)}?revision=${encodeURIComponent(row.revision)}`,{method:'DELETE'});await load();window.dispatchEvent(new Event('project-groups-changed'))}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  return <section aria-label="Windows group membership"><h4>Windows group membership</h4><p className="hint">Map a Windows security-group name or SID to a project role. Direct and group roles combine. Group membership uses the configured directory; direct project grants remain available if directory verification fails.</p>
    <form onSubmit={save} className="connection-actions"><label>Windows group or SID<input className="input" maxLength={256} value={group} disabled={!!revision} onChange={e=>setGroup(e.target.value)}/></label>
      <label>Group project role<select className="select" value={role} onChange={e=>setRole(e.target.value)}>{roles.map(role=><option key={role}>{role}</option>)}</select></label>
      <button className="btn" disabled={busy || !group.trim()}>Save group mapping</button>{revision && <button className="btn nav-button" type="button" onClick={()=>{setGroup('');setRevision(undefined)}}>Cancel group edit</button>}
    </form>
    <table className="table"><thead><tr><th>Windows group</th><th>Project permissions</th><th>Actions</th></tr></thead><tbody>{groups.map(row=><tr key={row.groupSid}><td style={{overflowWrap:'anywhere'}}>{row.groupName}<br/><span className="hint">{row.groupSid}</span></td><td>{row.permissions}</td><td><button className="btn nav-button" disabled={busy} onClick={()=>{setGroup(row.groupSid);setRevision(row.revision);setRole(row.permissions==='All'?'Administrator':row.permissions.includes('Deploy')?'Deployer':row.permissions.includes('Approve')?'Approver':row.permissions.includes('Query')?'QueryUser':'Viewer')}}>Edit group role</button><button className="btn nav-button" disabled={busy} onClick={()=>void remove(row)}>Remove group mapping</button></td></tr>)}</tbody></table>
    {error && <p role="alert">{error}</p>}{notice && <p role="status">{notice}</p>}
  </section>
}
