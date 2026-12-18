import { useEffect, useId, useRef, useState } from 'react'
import { apiFetch, getProfileSelections, listTargets, setProfileSelections, type Target } from '../api'
import { useWorkspace, useWorkspacePermission } from '../workspace'
import { ConnectionLabel } from './ConnectionContext'

type Profile={id:string,name:string,purpose:string,ownerUserId?:string,isService:boolean,allowBackgroundUse:boolean,disabled:boolean,expiresAtUtc?:string,server?:string,database?:string,headerColor?:string}

// One selection applies consistently to queries, explorer reads, comparisons,
// clone operations, and the binding frozen when submitting background work.
export default function CredentialSelections() {
  const {session}=useWorkspace()
  const canDeploy=useWorkspacePermission('Deploy')
  const [open,setOpen]=useState(false)
  const [targets,setTargets]=useState<Target[]>([])
  const [targetId,setTargetId]=useState('')
  const [profiles,setProfiles]=useState<Profile[]>([])
  const [selected,setSelected]=useState(getProfileSelections)
  const [error,setError]=useState('')
  const [loading,setLoading]=useState(false)
  const control=useRef<HTMLDivElement>(null)
  const trigger=useRef<HTMLButtonElement>(null)
  const panelId=useId()
  const selectedCount=Object.keys(selected).length
  const buttonLabel=`Credentials${selectedCount ? ` (${selectedCount} selected)`:''}`
  useEffect(()=>{
    if(!open)return
    function dismiss(event:PointerEvent) {
      if(!control.current?.contains(event.target as Node))setOpen(false)
    }
    function escape(event:KeyboardEvent) {
      if(event.key!=='Escape')return
      setOpen(false);trigger.current?.focus()
    }
    document.addEventListener('pointerdown',dismiss)
    document.addEventListener('keydown',escape)
    return ()=>{
      document.removeEventListener('pointerdown',dismiss)
      document.removeEventListener('keydown',escape)
    }
  },[open])
  useEffect(()=>{
    if(!open)return
    let active=true
    listTargets().then(items=>{if(active){setTargets(items);setTargetId(current=>items.some(t=>t.id===current)?current:items[0]?.id ?? '')}}).catch(e=>{if(active)setError(e.message)})
    return ()=>{active=false}
  },[open])
  useEffect(()=>{
    let active=true;setProfiles([]);setError('')
    if(!open || !targetId)return
    setLoading(true)
    apiFetch(`/api/workspace/profiles/${targetId}`).then(items=>{if(active)setProfiles(Array.isArray(items)?items:[])}).catch(e=>{if(active)setError(e.message)}).finally(()=>{if(active)setLoading(false)})
    return ()=>{active=false}
  },[open,targetId])
  const profile=profiles.find(p=>p.id===selected[targetId])
  function choose(id:string) {
    const next={...selected};if(id)next[targetId]=id;else delete next[targetId]
    setSelected(next);setProfileSelections(next)
  }
  return <div className="credential-selections" ref={control} onBlur={event=>{if(!event.currentTarget.contains(event.relatedTarget as Node))setOpen(false)}}>
    <button ref={trigger} type="button" className="btn nav-button credentials-button" aria-label={buttonLabel} title={buttonLabel} aria-expanded={open} aria-controls={panelId} onClick={()=>setOpen(value=>!value)}>
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><circle cx="15.5" cy="8.5" r="5.5"/><path d="m11.6 12.4-9.1 9.1H6v-3h3v-3h3"/></svg>
      <span className="credentials-button-label">Credentials</span>
      {!!selectedCount && <span className="credential-selection-count" aria-hidden="true">{selectedCount}</span>}
    </button>
    {open && <section id={panelId} className="card credential-panel" aria-label="Operation credentials">
      <div className="credential-panel-heading"><h3>Operation credentials</h3><button type="button" className="navigation-icon-button" aria-label="Close credentials" onClick={()=>{setOpen(false);trigger.current?.focus()}}><svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" aria-hidden="true"><path d="m6 6 12 12M6 18 18 6"/></svg></button></div>
      <p className="hint">Choose the entry used by operations on this connection in the current workspace. Background requests retain and recheck that entry and its grants. A read-only profile cannot deploy.</p>
      <label>Connection for credential selection<select className="select" value={targetId} onChange={e=>setTargetId(e.target.value)}>{targets.map(t=><option key={t.id} value={t.id}>{t.name}</option>)}</select></label>
      <label>Selected operation profile<select className="select" disabled={loading} value={selected[targetId] ?? ''} onChange={e=>choose(e.target.value)}><option value="">Automatic compatible profile</option>{profiles.map(p=><option key={p.id} value={p.id} disabled={p.disabled || !!p.expiresAtUtc && new Date(p.expiresAtUtc)<=new Date() || p.purpose==='ReadWrite' && p.ownerUserId!==session.userId && !canDeploy}>{p.name} · {p.isService?'service':'personal'} · {p.purpose}{p.allowBackgroundUse?' · background allowed':''}{p.disabled?' · disabled':''}{p.expiresAtUtc?` · expires ${new Date(p.expiresAtUtc).toLocaleString()}`:''}</option>)}</select></label>
      {profile && <p><ConnectionLabel name={targets.find(t=>t.id===targetId)?.name ?? ''} context={{entryId:profile.id,profileName:profile.name,...profile}}/></p>}
      {error && <p role="alert">{error}</p>}
      <button className="btn nav-button" type="button" onClick={()=>{setSelected({});setProfileSelections({})}}>Reset credential selections</button>
    </section>}
  </div>
}
