import {useEffect,useState} from 'react'
import {engineNames} from '../connections'
import {apiFetch,getDatabaseCatalog,getDatabaseColumns,listTargets,type DatabaseColumn,type Target,type SchemaMigrationDraft} from '../api'
import MigrationDraftEditor from '../components/MigrationDraftEditor'
import SuggestInput from '../components/SuggestInput'
import {columnSuggestions,findTable,schemaSuggestions,tableSuggestions,type CatalogTable} from '../sql/suggest'
import { errorMessage } from '../errors'
import ReferenceTablePicker,{type ReferenceTableName} from '../components/ReferenceTablePicker'
import '../styles/referenceData.css'

type Column={name:string,type:string}
type Change={id:string,kind:string,key:string,before:(string|null)[]|null,after:(string|null)[]|null,tableLabel?:string,columns?:Column[]}
type Preview={id:string,fingerprint:string,columns:Column[],inserts:number,updates:number,deletes:number,changes:Change[],tables?:{specification:ReferenceTableName & {keys:string[]},columns:Column[],changes:Change[]}[]}
export default function ReferenceDataPage({onOpenDeploy,onOpenQuery}:{onOpenDeploy?:(versions:string[])=>void,onOpenQuery?:(sql:string,targetId?:string)=>void}) {
  const [databaseTables,setDatabaseTables]=useState(true),[chosenTables,setChosenTables]=useState<ReferenceTableName[]>([]),[revision,setRevision]=useState(0)
  const [targets,setTargets]=useState<Target[]>([]),[source,setSource]=useState(''),[destination,setDestination]=useState('')
  const [schema,setSchema]=useState('dbo'),[table,setTable]=useState(''),[keys,setKeys]=useState(''),[ignored,setIgnored]=useState(''),[comparison,setComparison]=useState('Ordinal'),[identity,setIdentity]=useState('Reject')
  const [preview,setPreview]=useState<{signature:string,value:Preview}>(),[selected,setSelected]=useState<string[]>([]),[deletes,setDeletes]=useState(false),[draft,setDraft]=useState<{signature:string,value:SchemaMigrationDraft}>(),[busy,setBusy]=useState(false),[error,setError]=useState('')
  const [tables,setTables]=useState<CatalogTable[]>([]),[columns,setColumns]=useState<DatabaseColumn[]>([]),[suggestionNote,setSuggestionNote]=useState(''),[actualMySqlSchema,setActualMySqlSchema]=useState('')
  const split=(value:string)=>value.split(',').map(s=>s.trim()).filter(Boolean)
  const sourceTarget=targets.find(t=>t.id===source)
  const engine=sourceTarget?.engine ?? 'sqlserver'
  const destinations=targets.filter(t=>(t.engine ?? 'sqlserver')===engine && t.id!==source)
  const defaultSchema=(target?:Target)=>target?.engine==='postgresql'?'public':target?.engine==='mysql'?'current':'dbo'
  const known=findTable(tables,schema,table)
  const request=databaseTables?{sourceTargetId:source,destinationTargetId:destination,tables:chosenTables,stringComparison:comparison,maxRows:1000}:{sourceTargetId:source,destinationTargetId:destination,table:{schema,table,keys:split(keys),ignoredColumns:split(ignored),stringComparison:comparison,identityMode:identity,maxRows:1000}}
  const signature=JSON.stringify(request),previewSignature=`${revision}:${signature}`,result=preview?.signature===previewSignature?preview.value:undefined
  const draftSignature=JSON.stringify([previewSignature,result?.id,selected,deletes])
  useEffect(()=>{listTargets().then(items=>{setTargets(items);setSource(items[0]?.id ?? '');setSchema(defaultSchema(items[0]));setDestination(items.find(t=>t.id!==items[0]?.id && (t.engine ?? 'sqlserver')===(items[0]?.engine ?? 'sqlserver'))?.id ?? '')}).catch(e=>setError(e.message))},[])
  useEffect(()=>{const changed=()=>{setRevision(v=>v+1);setChosenTables([]);setPreview(undefined);setDraft(undefined)};window.addEventListener('credential-selection-changed',changed);return()=>window.removeEventListener('credential-selection-changed',changed)},[])
  // Suggestions come from the source database; they never block typing a name by hand.
  useEffect(()=>{
    let active=true
    setTables([]);setActualMySqlSchema('');setSuggestionNote('')
    if(!source || databaseTables)return
    setSuggestionNote('Loading table suggestions…')
    getDatabaseCatalog(source).then(catalog=>{if(!active)return;setActualMySqlSchema(catalog.tables?.[0]?.schema ?? '');setTables((catalog.tables??[]).map(t=>engine==='mysql'?{...t,schema:'current'}:t));setSuggestionNote('')})
      .catch(e=>{if(active)setSuggestionNote(`Suggestions are unavailable (${errorMessage(e, 'catalog failed')}). You can still type names.`)})
    return()=>{active=false}
  },[source,databaseTables,revision])
  useEffect(()=>{
    let active=true
    setColumns([])
    if(!source||!known||(engine==='mysql'&&!actualMySqlSchema))return
    getDatabaseColumns(source,{schema:engine==='mysql'?actualMySqlSchema:known.schema,name:known.name,type:'table'}).then(items=>{if(active)setColumns(items??[])}).catch(()=>{})
    return()=>{active=false}
  },[source,known?.schema,known?.name,engine,actualMySqlSchema,revision])
  async function compare(){setBusy(true);setError('');setDraft(undefined);setPreview(undefined);try{const value:Preview=await apiFetch(databaseTables?'/api/reference-data/compare-tables':'/api/reference-data/compare',{method:'POST',headers:{'Content-Type':'application/json'},body:signature});if(value.tables){value.columns=[];value.deletes=0;value.changes=value.tables.flatMap(t=>t.changes.map(c=>({...c,tableLabel:`${t.specification.schema}.${t.specification.table}`,columns:t.columns})))}setPreview({signature:previewSignature,value});setSelected(value.changes.filter(c=>c.kind!=='Delete').map(c=>c.id));setDeletes(false)}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  async function generate(){if(!result)return;setBusy(true);setError('');setDraft(undefined);try{const value:SchemaMigrationDraft=await apiFetch(`/api/reference-data/${result.id}/migration`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({fingerprint:result.fingerprint,changeIds:selected,includeDeletes:deletes})});setDraft({signature:draftSignature,value})}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  return <section className="card"><h2>Reference data</h2><p className="hint">Select source tables to compare by their database primary keys. Generate inserts and updates in foreign-key order, then review the script in Query or save a migration.</p>
    <label className="schema-toggle"><input type="checkbox" checked={!databaseTables} onChange={e=>{setDatabaseTables(!e.target.checked);setPreview(undefined);setDraft(undefined)}}/>Manual single-table comparison</label>
    <div className="connection-actions"><label>Source<select className="select" aria-label="Reference source" value={source} onChange={e=>{const next=targets.find(t=>t.id===e.target.value); setSource(e.target.value);setSchema(defaultSchema(next));if(destination===next?.id || (next?.engine ?? 'sqlserver')!==engine)setDestination('');setChosenTables([]);setPreview(undefined);setDraft(undefined)}}><option value="">Choose…</option>{targets.map(t=><option key={t.id} value={t.id}>{t.name}{t.engine && t.engine!=='sqlserver'?' · '+engineNames[t.engine]:''}</option>)}</select></label><label>Destination<select className="select" aria-label="Reference destination" value={destination} onChange={e=>{setDestination(e.target.value);setPreview(undefined);setDraft(undefined)}}><option value="">Choose…</option>{destinations.map(t=><option key={t.id} value={t.id}>{t.name}</option>)}</select></label></div>
    {engine!=='sqlserver' && <p className="hint">Choose two {engineNames[engine]} connections. {engine==='mysql'?'Use current as the schema to compare InnoDB tables in each selected database.':'Use the exact schema and column names, including case.'}</p>}
    {databaseTables?<ReferenceTablePicker source={source} revision={revision} selected={chosenTables} onChange={items=>{setChosenTables(items);setDraft(undefined)}}/>:<div className="connection-actions"><SuggestInput label="Schema" value={schema} maxLength={128} onChange={setSchema} suggestions={schemaSuggestions(tables)}/><SuggestInput label="Table" value={table} maxLength={128} onChange={setTable} suggestions={tableSuggestions(tables,schema)} onPick={item=>{if(item.meta)setSchema(item.meta)}}/><SuggestInput multi label="Key columns (comma separated)" value={keys} onChange={setKeys} suggestions={columnSuggestions(columns,ignored)}/><SuggestInput multi label="Ignored columns (comma separated)" value={ignored} onChange={setIgnored} suggestions={columnSuggestions(columns,keys)}/></div>}
    {suggestionNote && <p className="hint" aria-live="polite">{suggestionNote}</p>}
    <div className="connection-actions"><label>String comparison<select className="select" aria-label="Reference string comparison" value={comparison} onChange={e=>{setComparison(e.target.value);setDraft(undefined)}}><option value="Ordinal">Ordinal (exact)</option><option value="OrdinalIgnoreCase">Ordinal, ignore case</option></select></label>{!databaseTables && <label>Identity behavior<select className="select" aria-label="Reference identity behavior" value={identity} onChange={e=>setIdentity(e.target.value)}><option value="Reject">Reject identity columns</option><option value="Preserve">Preserve identity keys</option><option value="Ignore">Ignore generated identities</option></select></label>}<button className="btn" disabled={busy || !source || !destination || source===destination || (databaseTables?!chosenTables.length:!table.trim() || !keys.trim())} onClick={compare}>{busy?'Working…':'Compare reference data'}</button></div>
    {error && <p role="alert">{error}</p>}
    {result && <><p role="status">{result.inserts} inserts · {result.updates} updates{!databaseTables && ` · ${result.deletes} deletes`}</p>{result.tables && <p className="hint">Execution order: {result.tables.map(t=>`${t.specification.schema}.${t.specification.table}`).join(' → ')}</p>}{!databaseTables && <label className="schema-toggle"><input type="checkbox" checked={deletes} onChange={e=>{setDeletes(e.target.checked);if(!e.target.checked)setSelected(selected.filter(id=>result.changes.find(c=>c.id===id)?.kind!=='Delete'));setDraft(undefined)}}/>Allow explicitly selected deletes</label>}
      <p className="hint">NULL and empty text differ. Captures expire after 30 minutes; both profiles and compared rows are checked again before generation. Generated SQL locks the destination and checks it again before writing.</p>
      {!result.changes.length && <p className="hint">No changes to generate for the selected tables.</p>}
      <div style={{overflow:'auto',maxHeight:400}}><table className="table"><thead><tr><th>Select</th>{databaseTables && <th>Table</th>}<th>Change</th><th>Key</th><th>Before → After</th></tr></thead><tbody>{result.changes.map(change=><tr key={change.id}><td><input type="checkbox" aria-label={`Select ${change.kind} ${change.tableLabel?`${change.tableLabel} `:''}${change.key}`} disabled={change.kind==='Delete'&&!deletes} checked={selected.includes(change.id)} onChange={e=>{setSelected(e.target.checked?[...selected,change.id]:selected.filter(id=>id!==change.id));setDraft(undefined)}}/></td>{databaseTables && <td>{change.tableLabel}</td>}<td>{change.kind}</td><td>{change.key}</td><td>{(change.columns??result.columns).map((column,i)=><div key={column.name}>{column.name}: {change.before?.[i] ?? 'NULL'} → {change.after?.[i] ?? 'NULL'}</div>)}</td></tr>)}</tbody></table></div>
      <button className="btn" disabled={busy || !selected.length} onClick={generate}>Generate reviewed data migration</button>
    </>}{result && draft?.signature===draftSignature && <MigrationDraftEditor engine={engine} key={draft.value.fileName} draft={draft.value} onClose={()=>setDraft(undefined)} onOpenDeploy={onOpenDeploy} onOpenQuery={onOpenQuery?(sql=>onOpenQuery(sql,destination)):undefined}/>}
  </section>
}
