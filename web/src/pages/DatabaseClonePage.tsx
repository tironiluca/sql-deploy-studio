import { useEffect, useRef, useState } from 'react'
import * as api from '../api'
import OperationLoader from '../components/OperationLoader'
import {useWorkspacePermission} from '../workspace'
import { downloadFile } from '../sql/results'
import { errorMessage } from '../errors'
import { engineNames } from '../connections'

const statusLabel: Record<api.SchemaObject['status'], string> = { Identical:'Already identical', Different:'Different definition', SourceOnly:'Will be created', DestinationOnly:'Only in destination' }
const tableKey = (table: {schema:string, name:string}) => JSON.stringify([table.schema, table.name])
type Filter={schema:string,table:string,column:string,operator:string,type:string,value?:string|null}
type Mask={schema:string,table:string,column:string,kind:string}
type Job={id:string,status:string,phase:string,destinationTargetId:string,tablesCopied:number,rowsCopied:number,expiresAtUtc:string,quarantined:boolean}

export default function DatabaseClonePage() {
  const manage=useWorkspacePermission('ManageConnections')
  const [targets, setTargets] = useState<api.Target[]>([])
  const [sourceTargetId, setSourceTargetId] = useState('')
  const [destinationTargetId, setDestinationTargetId] = useState('')
  const [previewing, setPreviewing] = useState(false)
  const [preview, setPreview] = useState<api.DatabaseClonePreview>()
  const [previewError, setPreviewError] = useState('')
  const [dataTableKeys, setDataTableKeys] = useState<Set<string>>(new Set())
  const [excludedKeys, setExcludedKeys] = useState<Set<string>>(new Set())
  const [useReadCommitted, setUseReadCommitted] = useState(false)
  const [exporting, setExporting] = useState(false)
  const [cloning, setCloning] = useState(false)
  const [error, setError] = useState('')
  const [jobs,setJobs]=useState<Job[]>([]),[filters,setFilters]=useState<Filter[]>([]),[masks,setMasks]=useState<Mask[]>([]),[isolated,setIsolated]=useState(false),[expiry,setExpiry]=useState(()=>new Date(Date.now()+86400000-new Date().getTimezoneOffset()*60000).toISOString().slice(0,16))
  const submission=useRef<{signature:string,key:string}>()
  async function loadJobs(){const result=await api.apiFetch('/api/clone-jobs');setJobs(Array.isArray(result)?result:[])}
  useEffect(()=>{loadJobs().catch(e=>setError(e.message));const timer=setInterval(()=>loadJobs().catch(()=>{}),4000);return()=>clearInterval(timer)},[])

  useEffect(() => {
    api.listTargets().then(items => {
      setTargets(items)
      setSourceTargetId(items[0]?.id || '')
    }).catch(e=>setError(e.message))
  }, [])

  function resetPreview() { setExcludedKeys(new Set()); setPreview(undefined); setPreviewError(''); setDataTableKeys(new Set());setFilters([]);setMasks([]);setIsolated(false) }

  async function loadPreview() {
    if (!sourceTargetId || sourceTargetId === destinationTargetId) return
    setPreviewing(true); setPreviewError(''); setPreview(undefined); setError('');setFilters([]);setMasks([]);setIsolated(false)
    setUseReadCommitted(false)
    try {
      const loaded = await api.previewDatabaseClone(sourceTargetId, destinationTargetId)
      setExcludedKeys(new Set())
      setPreview(loaded)
      setDataTableKeys(new Set(loaded.tables.map(tableKey)))
    }
    catch (exception) { setPreviewError(errorMessage(exception, 'Could not build the clone preview.')) }
    finally { setPreviewing(false) }
  }

  function toggleTable(key: string, checked: boolean) {
    if (!checked) {
      setFilters(current => current.filter(f => tableKey({schema:f.schema, name:f.table}) !== key))
      setMasks(current => current.filter(m => tableKey({schema:m.schema, name:m.table}) !== key))
    }
    setDataTableKeys(current => {
      const next = new Set(current)
      if (checked) next.add(key); else next.delete(key)
      return next
    })
  }
  function toggleAllTables(checked: boolean) {
    setDataTableKeys(new Set(checked ? preview?.tables.map(tableKey).filter(k => !excludedKeys.has(k)) : []))
    if (!checked) { setFilters([]); setMasks([]) }
  }

  function excludeTable(key: string, checked: boolean) {
    setExcludedKeys(current => { const next = new Set(current); if (checked) next.add(key); else next.delete(key); return next })
    toggleTable(key, !checked)
  }

  function selection() {
    const tables = preview?.tables ?? []
    const keys = (selected: Set<string>) => tables.filter(t => selected.has(tableKey(t))).map(({schema, name}) => ({schema, name}))
    return {sourceTargetId, dataTables:keys(dataTableKeys), excludedTables:keys(excludedKeys), filters, masks,
      useReadCommitted: dataTableKeys.size > 0 && useReadCommitted}
  }

  async function exportScript() {
    setExporting(true); setError('')
    try {
      const response = await api.workspaceFetch('/api/database-clone/script', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(selection())})
      if (!response.ok) throw new Error((await response.json().catch(() => null))?.message || 'Could not generate the clone script.')
      downloadFile(`${preview?.sourceTargetName || 'database'}-clone.sql`, await response.blob())
    } catch (exception) { setError(errorMessage(exception, 'Could not generate the clone script.')) }
    finally { setExporting(false) }
  }

  async function clone() {
    if (!preview) return
    setCloning(true); setError('')
    try {
      const body=JSON.stringify({...selection(),destinationTargetId,expiresAtUtc:new Date(expiry).toISOString(),isolatedDisposableDestination:isolated})
      if(submission.current?.signature!==body)submission.current={signature:body,key:`clone-${crypto.randomUUID()}`}
      await api.apiFetch('/api/clone-jobs',{method:'POST',headers:{'Content-Type':'application/json','Idempotency-Key':submission.current.key},body});await loadJobs();setPreview(undefined)
    }
    catch (exception) { setError(errorMessage(exception, 'Database clone failed.')) }
    finally { setCloning(false) }
  }
  async function control(id:string,action:'cancel'|'cleanup'){setCloning(true);setError('');try{await api.apiFetch(`/api/clone-jobs/${id}/${action}`,{method:'POST',headers:{'Content-Type':'application/json'},body:action==='cleanup'?'{}':undefined});await loadJobs()}catch(e){setError((e as Error).message)}finally{setCloning(false)}}

  const engineOf = (id:string) => targets.find(t => t.id === id)?.engine ?? 'sqlserver'
  const engine = engineOf(sourceTargetId)
  const native = engine !== 'sqlserver'
  const destinations = targets.filter(t => t.id !== sourceTargetId && engineOf(t.id) === engine)
  const sourceObjects = preview?.schemaObjects.filter(item => item.status !== 'DestinationOnly') || []
  const conflictingObjects = preview?.schemaObjects.filter(item => item.status !== 'SourceOnly') || []
  const selectedTableCount = dataTableKeys.size
  const selectedRowCount = preview?.tables.filter(table => dataTableKeys.has(tableKey(table))).reduce((sum, table) => sum + table.rowCount, 0) || 0
  const allTablesSelected = !!preview && selectedTableCount > 0 && selectedTableCount === preview.tables.length - excludedKeys.size
  const heavyOperation = previewing
    ? 'Reading schema and estimated row counts.'
    : exporting ? 'Generating the SQL download…' : cloning
      ? 'Saving sandbox job request. Work continues in the background.'
      : ''
  const isWorking = previewing || cloning || exporting

  return <div className="card database-clone">
    <h2>Clone Database</h2>
    <p className="hint">Choose a source to download a clone script with data. Choose an empty disposable destination to run a sandbox job.</p>
    {native && <p className="hint">{engineNames[engine]} copies ordinary tables, primary and unique keys and local foreign keys into an empty database of the same engine. Defaults, checks, extra indexes, views and routines are omitted. Use isolated database-specific credentials. Cleanup removes copied objects and leaves the database in place.</p>}
    {heavyOperation && <OperationLoader message={heavyOperation} />}
    <div className="schema-targets">
      <label>Source <select className="select" value={sourceTargetId} disabled={isWorking} onChange={event => { setSourceTargetId(event.target.value); setDestinationTargetId(''); resetPreview() }}><option value="">Choose source…</option>{targets.map(target => <option key={target.id} value={target.id}>{target.name} · {engineNames[target.engine ?? 'sqlserver']}</option>)}</select></label>
      <span className="schema-arrow" aria-hidden="true">→</span>
      <label>Empty destination <select className="select" value={destinationTargetId} disabled={isWorking} onChange={event => { setDestinationTargetId(event.target.value); resetPreview() }}><option value="">Script download only</option>{destinations.map(target => <option key={target.id} value={target.id}>{target.name}</option>)}</select></label>
      <button className="btn" onClick={loadPreview} disabled={isWorking || !sourceTargetId || sourceTargetId === destinationTargetId}>{previewing ? 'Building preview…' : 'Preview changes'}</button>
    </div>
    {sourceTargetId === destinationTargetId && sourceTargetId && <p className="error-message">Source and destination must be different connections.</p>}
    {previewError && <p className="error-message">{previewError}</p>}
    {preview && <section className="approval-preview clone-preview" aria-label="Clone preview">
      <h3>Clone preview</h3>
      <p className="hint">{preview.sourceTargetName} → {preview.destinationTargetName || 'SQL file'}</p>
      {!preview.destinationIsEmpty && <p className="error-message">{preview.destinationTargetName} already contains schema objects. Cloning refuses to run until the destination is empty.</p>}

      <h4>Source schema objects ({sourceObjects.length})</h4>
      <ul className="approval-preview-targets clone-preview-list">
        {sourceObjects.map(item => <li key={item.key}>{item.type}: {item.schema ? `${item.schema}.` : ''}{item.name}</li>)}
        {!sourceObjects.length && <li>No supported schema objects were found in the source.</li>}
      </ul>

      {conflictingObjects.length > 0 && <>
        <h4>Existing objects in destination ({conflictingObjects.length})</h4>
        <ul className="approval-preview-targets clone-preview-list">
          {conflictingObjects.map(item => <li key={item.key}>{item.type}: {item.schema ? `${item.schema}.` : ''}{item.name} — {statusLabel[item.status]}</li>)}
        </ul>
      </>}

      <div className="schema-list-heading">
        <h4>Tables ({selectedTableCount} of {preview.tables.length} selected for data, {selectedRowCount.toLocaleString()} of {preview.totalRowCount.toLocaleString()} estimated row{preview.totalRowCount === 1 ? '' : 's'})</h4>
        <label className="schema-select-all"><input type="checkbox" checked={allTablesSelected} disabled={isWorking} onChange={event => toggleAllTables(event.target.checked)} /> Copy data for all included tables</label>
      </div>

      <section aria-label="Clone subsets and masking"><h4>Row subsets and masking</h4><p className="hint">Filters combine with AND for each table. Select related rows together so foreign key checks pass. Null requires a nullable column. Zero supports numbers and bits. Redact replaces text with X. Hash uses a per-job salt and needs room for 64 characters. {native && 'Use exact column names, including case.'} Review every sensitive column. Deselecting a data table clears its filters and masks.</p>
        {filters.map((filter,index)=><fieldset key={index}><legend>Row filter {index+1}</legend><label>Filter table<select className="select" aria-label={`Filter ${index+1} table`} value={tableKey({schema:filter.schema,name:filter.table})} onChange={e=>{const t=preview.tables.find(t=>tableKey(t)===e.target.value)!;setFilters(filters.map((f,i)=>i===index?{...f,schema:t.schema,table:t.name}:f))}}>{preview.tables.filter(t=>dataTableKeys.has(tableKey(t))).map(t=><option key={tableKey(t)} value={tableKey(t)}>{t.schema}.{t.name}</option>)}</select></label><label>Filter column<input className="input" value={filter.column} onChange={e=>setFilters(filters.map((f,i)=>i===index?{...f,column:e.target.value}:f))}/></label><label>Filter operator<select className="select" aria-label={`Filter ${index+1} operator`} value={filter.operator} onChange={e=>setFilters(filters.map((f,i)=>i===index?{...f,operator:e.target.value}:f))}>{['Equal','NotEqual','Greater','Less','IsNull','IsNotNull'].map(op=><option key={op}>{op}</option>)}</select></label><label>Filter type<select className="select" aria-label={`Filter ${index+1} type`} value={filter.type} onChange={e=>setFilters(filters.map((f,i)=>i===index?{...f,type:e.target.value}:f))}>{['Int','BigInt','Decimal','Bit','NVarChar','UniqueIdentifier','DateTime2'].map(type=><option key={type}>{type}</option>)}</select></label><label>Filter value<input className="input" disabled={filter.operator.startsWith('Is')} value={filter.value ?? ''} onChange={e=>setFilters(filters.map((f,i)=>i===index?{...f,value:e.target.value}:f))}/></label><button className="btn nav-button" onClick={()=>setFilters(filters.filter((_,i)=>i!==index))}>Remove filter {index+1}</button></fieldset>)}
        <button className="btn nav-button" disabled={isWorking||!selectedTableCount} onClick={()=>{const t=preview.tables.find(t=>dataTableKeys.has(tableKey(t)))!;setFilters([...filters,{schema:t.schema,table:t.name,column:'',operator:'Equal',type:'NVarChar',value:''}])}}>Add row filter</button>
        {masks.map((mask,index)=><fieldset key={index}><legend>Column mask {index+1}</legend><label>Mask table<select className="select" aria-label={`Mask ${index+1} table`} value={tableKey({schema:mask.schema,name:mask.table})} onChange={e=>{const t=preview.tables.find(t=>tableKey(t)===e.target.value)!;setMasks(masks.map((m,i)=>i===index?{...m,schema:t.schema,table:t.name}:m))}}>{preview.tables.filter(t=>dataTableKeys.has(tableKey(t))).map(t=><option key={tableKey(t)} value={tableKey(t)}>{t.schema}.{t.name}</option>)}</select></label><label>Mask column<input className="input" value={mask.column} onChange={e=>setMasks(masks.map((m,i)=>i===index?{...m,column:e.target.value}:m))}/></label><label>Mask kind<select className="select" aria-label={`Mask ${index+1} kind`} value={mask.kind} onChange={e=>setMasks(masks.map((m,i)=>i===index?{...m,kind:e.target.value}:m))}>{['Null','Zero','Redact','Hash'].map(kind=><option key={kind}>{kind}</option>)}</select></label><button className="btn nav-button" onClick={()=>setMasks(masks.filter((_,i)=>i!==index))}>Remove mask {index+1}</button></fieldset>)}
        <button className="btn nav-button" disabled={isWorking||!selectedTableCount} onClick={()=>{const t=preview.tables.find(t=>dataTableKeys.has(tableKey(t)))!;setMasks([...masks,{schema:t.schema,table:t.name,column:'',kind:'Redact'}])}}>Add column mask</button>
        {destinationTargetId && <><label>Sandbox expiry<input className="input" type="datetime-local" value={expiry} onChange={e=>setExpiry(e.target.value)}/></label><label><input type="checkbox" checked={isolated} onChange={e=>setIsolated(e.target.checked)}/>I reviewed sensitive columns and confirm the destination is isolated and disposable. {native ? 'Cleanup removes cloned objects.' : 'Cleanup may delete this database.'}</label></>}
      </section>
      <p className="hint">Clear Copy data to keep an empty table. Exclude table also omits its definition, related foreign keys and dependent modules.</p>
      <div className="clone-preview-tables">
        <table className="table">
          <thead><tr><th>Copy data</th><th>Exclude table</th><th>Table</th><th>Estimated rows</th></tr></thead>
          <tbody>
            {preview.tables.map(table => { const key = tableKey(table); return <tr key={key}>
              <td><input type="checkbox" checked={dataTableKeys.has(key)} disabled={isWorking || excludedKeys.has(key)} onChange={event => toggleTable(key, event.target.checked)} aria-label={`Copy data for ${table.schema}.${table.name}`} /></td>
              <td><input type="checkbox" checked={excludedKeys.has(key)} disabled={isWorking} onChange={event => excludeTable(key, event.target.checked)} aria-label={`Exclude table ${table.schema}.${table.name}`} /></td>
              <td>{table.schema}.{table.name}{table.hasIdentity ? ' (identity)' : ''}</td>
              <td>{table.rowCount.toLocaleString()}</td>
            </tr> })}
            {!preview.tables.length && <tr><td colSpan={4}>No user tables were found in the source.</td></tr>}
          </tbody>
        </table>
      </div>

      {selectedTableCount > 0 && <>
        <label htmlFor="clone-source-isolation">Source row isolation</label>{' '}
        <select id="clone-source-isolation" className="select" disabled={isWorking}
          value={useReadCommitted ? 'readCommitted' : 'snapshot'} aria-describedby="clone-source-isolation-hint"
          onChange={event => setUseReadCommitted(event.target.value === 'readCommitted')}>
          <option value="snapshot">Snapshot</option>
          <option value="readCommitted">Read committed (no snapshot)</option>
        </select>
        <p id="clone-source-isolation-hint" className="hint">{useReadCommitted
          ? 'Tables may reflect different points in time if the source changes during the copy. Reads can block writes or wait for them.'
          : native ? 'Snapshot uses repeatable read on a read-only source transaction.'
          : 'Snapshot reads rows from one point in time and requires ALLOW_SNAPSHOT_ISOLATION on the source.'}</p>
      </>}
      <div className="button-row clone-preview-actions">
        <button className="btn" onClick={exportScript} disabled={isWorking || filters.some(f=>!f.column) || masks.some(m=>!m.column)}>Download clone script</button>
        {destinationTargetId && <button className="btn" onClick={clone} disabled={isWorking || !destinationTargetId || !manage || !isolated || !expiry || !preview.destinationIsEmpty || filters.some(f=>!f.column) || masks.some(m=>!m.column)}>Queue sandbox clone job</button>}
      </div>
    </section>}
    {error && <p className="error-message">{error}</p>}
    <section aria-label="Sandbox jobs"><h3>Sandbox jobs</h3>{jobs.map(job=><article key={job.id}><h4>{targets.find(t=>t.id===job.destinationTargetId)?.name ?? job.destinationTargetId}</h4><p>{job.status}{job.quarantined?' · Quarantined':''}: {job.phase}</p><p>{job.tablesCopied} tables · {job.rowsCopied} rows · expires {new Date(job.expiresAtUtc).toLocaleString()}</p>{['Queued','Running'].includes(job.status)&&<button className="btn" disabled={isWorking} onClick={()=>control(job.id,'cancel')}>Cancel sandbox job</button>}{manage&&!['Running','Cleaning','Cleaned'].includes(job.status)&&<button className="btn btn-danger" disabled={isWorking} onClick={()=>control(job.id,'cleanup')}>{engineOf(job.destinationTargetId) === 'sqlserver' ? 'Clean up sandbox (deletes database)' : 'Clean up sandbox (removes cloned objects)'}</button>}</article>)}{!jobs.length&&<p>No sandbox jobs in this workspace.</p>}</section>
  </div>
}
