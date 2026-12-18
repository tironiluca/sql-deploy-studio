import { useEffect, useId, useRef, useState } from 'react'
import * as api from '../api'
import SelectionActions from './SelectionActions'
import PersonalMigrationImport from './PersonalMigrationImport'
import { errorMessage } from '../errors'

type Props = {
  // Selected migration versions.
  selected: string[]
  onChange: (versions: string[]) => void
  // Bump to re-fetch the list, e.g. after a new script is uploaded.
  reloadKey?: number
  onReadyChange?: (ready: boolean) => void
}

// Uploaded scripts are kept in the migrations folder, so a deployment must say
// which of them to run - otherwise every old script a target is missing runs too.
export default function MigrationPicker({ selected, onChange, reloadKey = 0, onReadyChange }: Props){
  const filterId = useId()
  const [items,setItems] = useState<api.MigrationFile[]>([])
  const [filter,setFilter] = useState('')
  const [error,setError] = useState('')
  const [loading,setLoading] = useState(true)
  const [retry,setRetry] = useState(0)
  const latest = useRef({ selected, onChange, onReadyChange })
  latest.current = { selected, onChange, onReadyChange }

  useEffect(()=>{
    let active = true
    setLoading(true); setError('')
    latest.current.onReadyChange?.(false)
    api.listMigrations().then(list=>{
      if(!active) return
      setItems(list)
      // Forget versions whose script no longer exists.
      const kept = latest.current.selected.filter(v => list.some(m => m.version === v))
      if(kept.length !== latest.current.selected.length) latest.current.onChange(kept)
      latest.current.onReadyChange?.(true)
    }).catch(e=>{ if(active) setError(errorMessage(e, 'Could not load migrations.')) })
      .finally(()=>{ if(active) setLoading(false) })
    return ()=>{ active = false }
  },[reloadKey, retry])

  const needle = filter.trim().toLowerCase()
  const visible = needle ? items.filter(m => `${m.file} ${m.topic ?? ''} ${m.releaseVersion ?? ''}`.toLowerCase().includes(needle)) : items
  const versionsOf = (list: api.MigrationFile[]) => list.map(m => m.version)
  const selectedCount = items.filter(m => selected.includes(m.version)).length

  return (
    <div className="migration-picker">
      <label htmlFor={filterId}>Migrations to deploy</label>
      <input id={filterId} className="input" placeholder='Filter by file name, topic or version group…' value={filter} onChange={e=>setFilter(e.target.value)} />
      <SelectionActions total={items.length} filtered={visible.length} selected={selectedCount} isFiltered={!!needle} disabled={loading || !!error}
        onSelectAll={()=>onChange(versionsOf(items))}
        onSelectFiltered={()=>onChange([...new Set([...selected, ...versionsOf(visible)])])}
        onClear={()=>onChange([])} />
      <div className="connection-list migration-list">
        {loading && <p className="hint" style={{padding:'4px 8px'}}>Loading migrations…</p>}
        {error && <div style={{padding:'8px'}}><p className="error-message" role="alert">{error}</p><button type="button" className="btn nav-button" onClick={()=>setRetry(n=>n+1)}>Retry migrations</button></div>}
        {!loading && !error && !items.length && <p className="hint" style={{padding:'4px 8px'}}>No migrations yet — upload a .sql file or paste a script below.</p>}
        {!loading && !error && !!items.length && !visible.length && <p className="hint" style={{padding:'4px 8px'}}>No migrations match the filter.</p>}
        {!loading && !error && visible.map(m=>(
          <label key={m.file} className="migration-option">
            <input type='checkbox' checked={selected.includes(m.version)} onChange={e=>{
              onChange(e.target.checked ? [...new Set([...selected, m.version])] : selected.filter(v=>v!==m.version))
            }}/>
            <span className="migration-file">{m.file}</span>
            <span className="migration-meta">{m.topic || 'Ungrouped'} / {m.releaseVersion || 'No version group'} · Step {m.step ?? 0} · {m.hasDown ? 'Includes rollback' : 'No Down script'}</span>
          </label>
        ))}
      </div>
      <PersonalMigrationImport onImported={versions=>{onChange([...new Set([...selected,...versions])]);setRetry(n=>n+1)}}/>
    </div>
  )
}
