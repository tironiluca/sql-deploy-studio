import { useState } from 'react'
import * as api from '../api'
import { useWorkspace, useWorkspacePermission } from '../workspace'
import { SqlCode } from '../sql/highlight'

export default function PersonalMigrationImport({onImported}:{onImported:(versions:string[])=>void}) {
  const {session}=useWorkspace()
  const canDeploy=useWorkspacePermission('Deploy')
  const [open,setOpen]=useState(false)
  const [items,setItems]=useState<api.MigrationFile[]>([])
  const [selected,setSelected]=useState<string[]>([])
  const [filter,setFilter]=useState('')
  const [preview,setPreview]=useState<api.MigrationScript>()
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const [message,setMessage]=useState('')
  if(!session.workspaceId.startsWith('project:') || !canDeploy) return null
  async function load() {
    setOpen(true);setBusy(true);setError('');setMessage('')
    try {setItems(await api.listPersonalMigrations());setSelected([]);setPreview(undefined)}
    catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  async function copy() {
    setBusy(true);setError('');setMessage('')
    try {
      const outcome=await api.importPersonalMigrations(items.filter(m=>selected.includes(m.file)).map(m=>({file:m.file,revision:m.revision!})))
      setMessage(`Copied ${outcome.versions.length} ${outcome.versions.length===1?'script':'scripts'} into this project. Ready to select for deployment.`)
      setSelected([]);onImported(outcome.versions)
    } catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  const needle=filter.trim().toLowerCase()
  const visible=items.filter(m=>`${m.file} ${m.version} ${m.topic ?? ''} ${m.releaseVersion ?? ''}`.toLowerCase().includes(needle))
  const allShown=visible.length>0 && visible.every(m=>selected.includes(m.file))
  return <section className="personal-migrations" aria-label="Personal migration library" data-expanded={open}>
    <button type="button" className="btn nav-button" aria-expanded={open} disabled={busy} onClick={()=>open?setOpen(false):void load()}>{open?'Close personal scripts':'Choose from My workspace'}</button>
    {open && <>
      <h4>Personal migration scripts</h4>
      <p className="hint">Copy scripts into this project to deploy them here. Topic, version group and step come with each copy. Your personal originals stay available.</p>
      <label>Filter personal scripts<input className="input" value={filter} disabled={busy} onChange={e=>setFilter(e.target.value)}/></label>
      <div className="migration-actions">
        <label><input type="checkbox" checked={allShown} disabled={busy || !visible.length} onChange={()=>setSelected(current=>allShown?current.filter(f=>!visible.some(m=>m.file===f)):[...new Set([...current,...visible.map(m=>m.file)])])}/> Select all shown personal scripts</label>
        <button type="button" className="btn nav-button" disabled={busy} onClick={()=>void load()}>Refresh personal scripts</button>
      </div>
      {busy && <p role="status">Loading or copying scripts…</p>}
      {!busy && !error && !visible.length && <p className="hint">{items.length?'No personal scripts match.':'No scripts in My workspace yet.'}</p>}
      <div className="connection-list migration-list">{visible.map(m=><div key={m.file} className="migration-option">
        <label><input type="checkbox" disabled={busy} checked={selected.includes(m.file)} onChange={e=>setSelected(current=>e.target.checked?[...current,m.file]:current.filter(f=>f!==m.file))}/><span>{m.file}</span>
          <small> · {m.topic || 'Ungrouped'} / {m.releaseVersion || 'No version group'} / Step {m.step ?? 0}</small></label>
        <button type="button" className="btn nav-button" disabled={busy} aria-label={`Preview personal ${m.file}`} onClick={async()=>{setBusy(true);setError('');try{setPreview(await api.getPersonalMigration(m.file))}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>Preview</button>
      </div>)}</div>
      {preview && <div><h4>{preview.file}</h4><pre className="sql-code migration-preview" tabIndex={0} aria-label="Personal migration SQL"><SqlCode sql={preview.content}/></pre></div>}
      <div className="migration-actions"><button type="button" className="btn" disabled={busy || !selected.length || selected.length>100} onClick={()=>void copy()}>Copy {selected.length || 'selected'} to project</button>
        <span className="hint">{selected.length} selected · maximum 100 per copy</span></div>
    </>}
    {error && <p className="error-message" role="alert">{error}</p>}{message && <p role="status">{message}</p>}
  </section>
}
