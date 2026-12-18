import { useEffect, useRef, useState } from 'react'
import { apiFetch, type QueryAsset, type QueryParameter } from '../api'
import { useWorkspacePermission } from '../workspace'

export default function SavedQueries({sql,parameters,onOpen,onInsert}:{sql:string,parameters:QueryParameter[],onOpen:(sql:string,parameters:QueryParameter[])=>void,onInsert:(sql:string,parameters:QueryParameter[])=>void}) {
  const canSave=useWorkspacePermission('Query')
  const library=useRef<HTMLDetailsElement>(null)
  const [queries,setQueries]=useState<QueryAsset[]>([])
  const [id,setId]=useState('')
  const [name,setName]=useState('')
  const [kind,setKind]=useState<'Query'|'Snippet'>('Query')
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const [history,setHistory]=useState<Array<{id:string,sql:string,executedAtUtc:string,parameters?:QueryParameter[]}>>([])
  async function load(){setQueries(await apiFetch('/api/account/queries'))}
  useEffect(()=>{load().catch(e=>setError(e.message))},[])
  const current=queries.find(q=>q.id===id)
  function open(sql:string,parameters:QueryParameter[]=[]){onOpen(sql,parameters);if(library.current)library.current.open=false}
  return <details className="saved-query-library" ref={library} onKeyDown={event=>{if(event.key==='Escape' && library.current){library.current.open=false;library.current.querySelector('summary')?.focus();event.stopPropagation()}}}><summary>Saved query library</summary>
    <div className="query-library-panel">
    <p className="hint">Queries and snippets are saved in this workspace and shared with project members. Only SQL and parameter definitions are saved; keep secrets out of SQL.</p>
    <select className="select" aria-label="Saved query" value={id} onChange={e=>{const q=queries.find(q=>q.id===e.target.value);setId(e.target.value);setName(q?.name ?? '');setKind(q?.kind ?? 'Query')}}><option value="">New saved query</option>{queries.map(q=><option key={q.id} value={q.id}>{q.kind==='Snippet'?'Snippet · ':''}{q.name}</option>)}</select>
    <input className="input" aria-label="Saved query name" value={name} maxLength={100} onChange={e=>setName(e.target.value)} placeholder="Query name"/>
    <label>Save as<select className="select" value={kind} onChange={e=>setKind(e.target.value as 'Query'|'Snippet')}><option>Query</option><option>Snippet</option></select></label>
    <button className="btn" disabled={!canSave || busy || !name.trim() || !sql.trim()} onClick={async()=>{setBusy(true);setError('');try{const q=await apiFetch('/api/account/queries',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({id:id || null,name,sql,kind,parameters,revision:current?.revision})});await load();setId(q.id)}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>Save current SQL</button>
    <button className="btn nav-button" disabled={!current} onClick={()=>current && open(current.sql,current.parameters)}>Open saved query</button>
    {current?.kind==='Snippet' && <button className="btn nav-button" onClick={()=>{onInsert(current.sql,current.parameters ?? []);if(library.current)library.current.open=false}}>Insert snippet</button>}
    <button className="btn nav-button" disabled={!canSave || busy || !current} onClick={async()=>{if(!current)return;setBusy(true);setError('');try{await apiFetch(`/api/account/queries/${current.id}?revision=${encodeURIComponent(current.revision)}`,{method:'DELETE'});setId('');setName('');await load()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>Delete saved query</button>
    <button className="btn nav-button" disabled={busy} onClick={()=>{setError('');load().catch(e=>setError(e.message))}}>Refresh saved queries</button>
    {error && <p role="alert">{error}</p>}
    <button className="btn nav-button" onClick={async()=>{try{setHistory(await apiFetch('/api/account/query-history'))}catch(e){setError((e as Error).message)}}}>Load my query history</button>
    <button className="btn nav-button" disabled={!history.length} onClick={async()=>{try{await apiFetch('/api/account/query-history',{method:'DELETE'});setHistory([])}catch(e){setError((e as Error).message)}}}>Clear my query history</button>
    {history.map(entry=><p key={entry.id}><button className="link-button" onClick={()=>open(entry.sql,entry.parameters)}>{new Date(entry.executedAtUtc).toLocaleString()} · {entry.sql.slice(0,80)}</button></p>)}
    </div>
  </details>
}
