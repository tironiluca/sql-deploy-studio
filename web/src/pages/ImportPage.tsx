import { workspaceFetch } from '../api'
import { useState } from 'react'

export default function ImportPage(){
  const demo = {
    ConnectionStrings: {
      APP_EU_PROD: "Server=...; Database=...; User ID=...; Password=..."
    }
  }
  const [text,setText] = useState(JSON.stringify(demo, null, 2))
  const [result,setResult] = useState<any>(null)
  const [error,setError] = useState<string>('')

  async function submit(){
    setError(''); setResult(null);
    try{
      const payload = JSON.parse(text)
      const r = await workspaceFetch('/api/targets/bulkJson', {
        method:'POST',
        headers:{'Content-Type':'application/json'},
        body: JSON.stringify(payload)
      })
      if(!r.ok){
        const body = await r.json().catch(()=>null)
        setError(body?.message || body?.error || body?.title || 'Import failed')
        return
      }
      const j = await r.json(); setResult(j)
    }catch(e:any){
      setError(e.message || 'Parse error')
    }
  }

  return (
    <div className="card">
      <h2>Bulk Import – ConnectionStrings JSON</h2>
      <p>For SQL Server connections, paste either an object with <span className="kbd">ConnectionStrings</span> or a flat object of name → connection string.</p>
      <textarea className="textarea" rows={14} value={text} onChange={e=>setText(e.target.value)} />
      <div style={{display:'flex', gap:8, marginTop:8}}>
        <button className="btn" onClick={submit}>Import</button>
      </div>
      {error && <p style={{color:'var(--err)'}}>{error}</p>}
      {result && <div style={{marginTop:12, display:'flex', gap:8}}>
        <span className="badge">Created: {result.created?.length ?? 0}</span>
        <span className="badge">Updated: {result.updated?.length ?? 0}</span>
      </div>}
    </div>
  )
}
