import {useEffect,useState} from 'react'
import {apiFetch} from '../api'
import {errorMessage} from '../errors'

export type ReferenceTableName={schema:string,table:string}
type Table=ReferenceTableName & {keys:string[],references:{schema:string,table:string}[]}
export const referenceTableKey=(table:ReferenceTableName)=>JSON.stringify([table.schema,table.table])

export default function ReferenceTablePicker({source,revision,selected,onChange}:{source:string,revision:number,selected:ReferenceTableName[],onChange:(tables:ReferenceTableName[])=>void}) {
  const [tables,setTables]=useState<Table[]>([]),[filter,setFilter]=useState(''),[loading,setLoading]=useState(false),[error,setError]=useState('')
  useEffect(()=>{
    let active=true
    setTables([]);setError('');setLoading(!!source);setFilter('')
    if(source)apiFetch(`/api/reference-data/targets/${encodeURIComponent(source)}/tables`).then((items:Table[])=>{
      if(active){if(!Array.isArray(items))throw new Error('Invalid table catalog.');setTables(items)}
    }).catch(e=>{if(active)setError(errorMessage(e,'Could not load reference tables.'))}).finally(()=>{if(active)setLoading(false)})
    return()=>{active=false}
  },[source,revision])
  const visible=tables.filter(t=>`${t.schema}.${t.table}`.toLowerCase().includes(filter.toLowerCase()))
  return <fieldset className="reference-table-picker"><legend>Source tables</legend>
    <p className="hint">Select up to 20 tables. Primary keys and foreign-key order are read from both databases. Identity keys are preserved. Destination-only rows are retained.</p>
    <label>Filter tables <input className="input" value={filter} onChange={e=>setFilter(e.target.value)}/></label>
    {loading && <p role="status">Loading source tables…</p>}
    {error && <p role="alert">{error}</p>}
    {!loading && !error && source && !visible.length && <p className="hint">No matching tables.</p>}
    <div className="reference-table-list">{visible.map(table=>{
      const key=referenceTableKey(table),checked=selected.some(t=>referenceTableKey(t)===key)
      return <label className="reference-table-option" key={key}><input type="checkbox" aria-label={`Select table ${table.schema}.${table.table}`} checked={checked} disabled={!table.keys.length || !checked && selected.length>=20} onChange={e=>onChange(e.target.checked?[...selected,{schema:table.schema,table:table.table}]:selected.filter(t=>referenceTableKey(t)!==key))}/>
        <span><strong>{table.schema}.{table.table}</strong><span className="hint">{table.keys.length?`Primary key: ${table.keys.join(', ')}`:'No primary key — unavailable'}{table.references.length?` · References: ${[...new Set(table.references.map(r=>`${r.schema}.${r.table}`))].join(', ')}`:''}</span></span>
      </label>
    })}</div><p className="hint">{selected.length} table{selected.length===1?'':'s'} selected</p>
  </fieldset>
}
