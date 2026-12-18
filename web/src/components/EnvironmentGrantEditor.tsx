import { useEffect,useState } from 'react'
import { apiFetch } from '../api'

export type ActionGrant={userId?:string|null,groupSid?:string|null,permissions:string}
const actions=['Query','Deploy','Approve','ManageConnections']
export default function EnvironmentGrantEditor({allowGroups,grants,onChange}:{allowGroups:boolean,grants:ActionGrant[]|null,onChange:(grants:ActionGrant[]|null)=>void}) {
  const [members,setMembers]=useState<{id:string,name:string}[]>([]),[groups,setGroups]=useState<{groupSid:string,groupName:string}[]>([])
  const [kind,setKind]=useState('User'),[subject,setSubject]=useState(''),[selected,setSelected]=useState<string[]>(['Query']),[error,setError]=useState('')
  useEffect(()=>{let active=true;async function load(){try{const [members,groups]=await Promise.all([apiFetch('/api/workspace/members'),allowGroups ? apiFetch('/api/project-groups') : []]);if(active){setMembers(members);setGroups(groups)}}catch(e){if(active)setError((e as Error).message)}}void load();const refresh=()=>void load();window.addEventListener('project-groups-changed',refresh);return()=>{active=false;window.removeEventListener('project-groups-changed',refresh)}},[allowGroups])
  return <fieldset><legend>Environment action grants</legend><label className="schema-toggle"><input type="checkbox" checked={grants!==null} onChange={e=>onChange(e.target.checked?[]:null)}/>Restrict actions in this environment</label>
    <p className="hint">Project roles remain the upper limit. With restrictions enabled, only the listed accounts and groups receive their selected actions. An empty list denies these actions to everyone; project administrators can still edit this policy.</p>
    {grants!==null && <><div className="connection-actions">{allowGroups && <label>Grant subject type<select className="select" value={kind} onChange={e=>{setKind(e.target.value);setSubject('')}}><option>User</option><option>Group</option></select></label>}
      <label>{allowGroups ? 'Grant account or group' : 'Grant account'}<select className="select" value={subject} onChange={e=>setSubject(e.target.value)}><option value="">Choose a subject</option>{kind==='User'?members.map(member=><option key={member.id} value={member.id}>{member.name}</option>):groups.map(group=><option key={group.groupSid} value={group.groupSid}>{group.groupName}</option>)}</select></label></div>
      <div className="connection-actions">{actions.map(action=><label key={action}><input type="checkbox" checked={selected.includes(action)} onChange={e=>setSelected(e.target.checked?[...selected,action]:selected.filter(item=>item!==action))}/>{action}</label>)}</div>
      <button className="btn nav-button" type="button" disabled={!subject || !selected.length} onClick={()=>{onChange([...grants,{userId:kind==='User'?subject:null,groupSid:kind==='Group'?subject:null,permissions:selected.join(', ')}]);setSubject('')}}>Add environment grant</button>
      <ul>{grants.map((grant,index)=><li key={index}>{grant.userId?members.find(member=>member.id===grant.userId)?.name ?? grant.userId:groups.find(group=>group.groupSid===grant.groupSid)?.groupName ?? grant.groupSid} · {grant.permissions} <button className="btn nav-button" type="button" onClick={()=>onChange(grants.filter((_,i)=>i!==index))}>Remove environment grant</button></li>)}</ul></>}
    {error && <p role="alert">{error}</p>}
  </fieldset>
}
