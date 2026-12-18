import { useEffect, useState } from 'react'
import { apiFetch } from '../api'
import { useWorkspace } from '../workspace'

type Credential={id:string,repositoryUrl:string,isService:boolean,allowBackgroundUse:boolean,disabled:boolean,revision:string}
export default function RepositoryCredentials(){
  const {session}=useWorkspace()
  const [items,setItems]=useState<Credential[]>([])
  const [id,setId]=useState('')
  const [url,setUrl]=useState('')
  const [token,setToken]=useState('')
  const [service,setService]=useState(false)
  const [background,setBackground]=useState(false)
  const [disabled,setDisabled]=useState(false)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const [message,setMessage]=useState('')
  async function load(){const value=await apiFetch('/api/workspace/repository-credentials');setItems(Array.isArray(value)?value:[])}
  useEffect(()=>{load().catch(e=>setError(e.message))},[])
  const current=items.find(p=>p.id===id)
  return <section className="settings-section"><h3>Git repository credentials</h3><p className="hint">Reusable personal or project credentials. Deleting a Git Sync task keeps its credential in this library. Tokens are never displayed.</p>
    <form onSubmit={async e=>{e.preventDefault();setBusy(true);setError('');setMessage('');try{const result=await apiFetch('/api/workspace/repository-credentials',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({id:id || null,repositoryUrl:url,personalAccessToken:token || null,isService:service,allowBackgroundUse:background,disabled,revision:current?.revision})});setToken('');await load();setId(result.id);setMessage('Repository credential saved.')}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>
      <label>Saved repository credential<select className="select" value={id} onChange={e=>{setId(e.target.value);const p=items.find(p=>p.id===e.target.value);setUrl(p?.repositoryUrl??'');setService(p?.isService??false);setBackground(p?.allowBackgroundUse??false);setDisabled(p?.disabled??false);setToken('')}}><option value="">New credential</option>{items.map(p=><option key={p.id} value={p.id}>{p.repositoryUrl} ({p.isService?'project service':'personal'})</option>)}</select></label>
      <label>Repository credential URL<input className="input" type="url" required value={url} onChange={e=>setUrl(e.target.value)} placeholder="https://…"/></label>
      <label>Repository token<input className="input" type="password" autoComplete="new-password" required={!id} value={token} onChange={e=>setToken(e.target.value)} placeholder={id?'Leave blank to retain the token':'Personal access token'}/></label>
      {!session.workspaceId.startsWith('user:') && <label className="schema-toggle"><input type="checkbox" disabled={!!id} checked={service} onChange={e=>setService(e.target.checked)}/>Share credential use with this project</label>}
      <label className="schema-toggle"><input type="checkbox" checked={background} onChange={e=>setBackground(e.target.checked)}/>Allow unattended Git publishing</label>
      <label className="schema-toggle"><input type="checkbox" checked={disabled} onChange={e=>setDisabled(e.target.checked)}/>Disable repository credential</label>
      <button className="btn" disabled={busy}>Save repository credential</button>
    </form>{error && <p role="alert">{error}</p>}{message && <p role="status">{message}</p>}
  </section>
}
