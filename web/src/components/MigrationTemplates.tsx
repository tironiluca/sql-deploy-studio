import {useState} from 'react'
import {apiFetch,listTargets,type Target,type SchemaMigrationDraft} from '../api'
import {engineNames,type DatabaseEngine} from '../connections'
import MigrationDraftEditor from './MigrationDraftEditor'

export default function MigrationTemplates({onOpenDeploy}:{onOpenDeploy?:(versions:string[])=>void}) {
  const [kind,setKind]=useState('Expand'),[version,setVersion]=useState(''),[schema,setSchema]=useState('dbo'),[table,setTable]=useState(''),[column,setColumn]=useState(''),[type,setType]=useState('nvarchar(200)'),[keyColumn,setKeyColumn]=useState('Id'),[sourceColumn,setSourceColumn]=useState(''),[backfillId,setBackfillId]=useState<string>(()=>crypto.randomUUID()),[batchSize,setBatchSize]=useState(1000),[draft,setDraft]=useState<SchemaMigrationDraft>(),[busy,setBusy]=useState(false),[error,setError]=useState(''),[targets,setTargets]=useState<Target[]>([]),[target,setTarget]=useState(''),[progress,setProgress]=useState<any[]>([])
  const [engine,setEngine]=useState<DatabaseEngine>('sqlserver')
  const nativeTypes:Record<string,string>={
    'bit':'boolean','nvarchar(200)':'varchar(200)','nvarchar(4000)':'varchar(4000)',
    'uniqueidentifier':engine==='postgresql'?'uuid':'char(36)',
    'datetime2(7)':engine==='postgresql'?'timestamp(6)':'datetime(6)',
  }
  const request={engine,kind,version,schema,table,column,type,keyColumn,sourceColumn,backfillId,batchSize},signature=JSON.stringify(request)
  const [draftSignature,setDraftSignature]=useState('')
  async function generate(){setBusy(true);setError('');try{setDraft(await apiFetch('/api/templates/migration',{method:'POST',headers:{'Content-Type':'application/json'},body:signature}));setDraftSignature(signature)}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  async function check(){setBusy(true);setError('');try{if(!targets.length)setTargets(await listTargets());if(target){const result=await apiFetch(`/api/templates/backfills/${target}`);setProgress(Array.isArray(result)?result:[])}}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  return <details className="template-panel"><summary>Expand, backfill and contract templates</summary><section aria-label="Migration templates"><p className="hint">Generate a migration draft for review. Separate compatible schema expansion, chunked data copying and destructive contraction into independently reviewed releases.</p>
    <div className="connection-actions"><label>Template database engine<select className="select" value={engine} onChange={event=>{
      const next=event.target.value as DatabaseEngine
      setEngine(next)
      setSchema(next==='postgresql'?'public':next==='mysql'?'current':'dbo')
    }}>{Object.entries(engineNames).map(([value,label])=><option key={value} value={value}>{label}</option>)}</select></label>
    <label>Migration template<select className="select" aria-label="Migration template" value={kind} onChange={e=>setKind(e.target.value)}><option>Expand</option><option>Backfill</option><option>Contract</option></select></label><label>Template migration version<input className="input" value={version} onChange={e=>setVersion(e.target.value)}/></label>{engine==='mysql'?<span className="hint">Uses the selected database</span>:<label>Template schema<input className="input" value={schema} onChange={e=>setSchema(e.target.value)}/></label>}<label>Template table<input className="input" value={table} onChange={e=>setTable(e.target.value)}/></label><label>Destination column<input className="input" value={column} onChange={e=>setColumn(e.target.value)}/></label></div>
    {kind==='Expand'&&<label>Nullable column type<select className="select" value={type} onChange={e=>setType(e.target.value)}>{['int','bigint','bit','nvarchar(200)','nvarchar(4000)','decimal(18,2)','datetime2(7)','uniqueidentifier'].map(t=><option key={t} value={t}>{engine==='sqlserver'?t:nativeTypes[t]??t}</option>)}</select></label>}
    {kind==='Backfill'&&<><div className="connection-actions"><label>Stable integer key<input className="input" value={keyColumn} onChange={e=>setKeyColumn(e.target.value)}/></label><label>Copy from column<input className="input" value={sourceColumn} onChange={e=>setSourceColumn(e.target.value)}/></label><label>Rows per chunk<input className="input" type="number" min={1} max={10000} value={batchSize} onChange={e=>setBatchSize(Number(e.target.value))}/></label><label>Stable backfill ID<input className="input" value={backfillId} onChange={e=>setBackfillId(e.target.value)}/></label></div><p className="hint">Each committed chunk saves its checkpoint in the target database. Preserve the ID and exact script to resume after journal reconciliation. Existing non-NULL destination values are preserved. Coordinate concurrent writes and validate all data before contract.</p></>}
    {kind==='Contract'&&<p className="hint">Dropping a column removes its data. This draft has no automatic Down. Confirm application compatibility, dependencies, data validation and a recovery backup before approval.</p>}
    <button className="btn" disabled={busy||!version||!table||!column} onClick={generate}>Generate migration template draft</button>
    {error&&<p role="alert">{error}</p>}{draft&&signature===draftSignature&&<MigrationDraftEditor engine={engine} key={draftSignature} draft={draft} onClose={()=>setDraft(undefined)} onOpenDeploy={onOpenDeploy}/>}
    <details><summary>Backfill checkpoints</summary><button className="btn nav-button" disabled={busy} onClick={check}>Load connections and checkpoints</button><label>Checkpoint connection<select className="select" value={target} onChange={e=>{setTarget(e.target.value);setProgress([])}}><option value="">Choose…</option>{targets.map(t=><option key={t.id} value={t.id}>{t.name} · {engineNames[t.engine??'sqlserver']}</option>)}</select></label><ul>{progress.map(p=><li key={p.id}>{p.id}: {p.status}; last key {p.lastKey ?? 'none'} / {p.upperKey ?? 'none'}; {p.rowsChanged} rows changed</li>)}</ul></details>
  </section></details>
}
