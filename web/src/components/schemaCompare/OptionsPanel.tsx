import { useEffect, useRef, useState } from 'react'
import type { SchemaCompareNameOverride, SchemaCompareOptions } from '../../api'
import type { DatabaseEngine } from '../../connections'
import { schemaTypesFor } from '../../schemaObjectTypes'
import SchemaCompareOptionsFields from '../SchemaCompareOptionsFields'
import { Icon } from './primitives'
import ComparisonPresets from './ComparisonPresets'

export type OptionsTab = 'rules' | 'script' | 'types' | 'names' | 'presets'

type Props = {
  /** False while another page is showing, so Escape there does not close this panel. */
  isActive?: boolean
  engine?: DatabaseEngine
  types: string[]
  setIncludedObjectTypes: (update: (current: string[]) => string[]) => void
  options: SchemaCompareOptions
  setOptions: (update: (current: SchemaCompareOptions) => SchemaCompareOptions) => void
  nameOverrides: SchemaCompareNameOverride[]
  busy: boolean
  onRemoveOverride: (id: string) => void
  onClose: () => void
}

/** Visual Studio style Options window: comparison rules, object types and the shared ignored constraint names. */
export default function OptionsPanel({ engine = 'sqlserver', isActive = true, types, setIncludedObjectTypes, options, setOptions, nameOverrides, busy, onRemoveOverride, onClose }: Props) {
  const native = engine !== 'sqlserver'
  const schemaObjectTypes = schemaTypesFor(engine)
  const [tab, setTab] = useState<OptionsTab>(native ? 'types' : 'rules')
  const first = useRef<HTMLButtonElement>(null)
  const close = useRef(onClose)
  close.current = onClose
  useEffect(() => { first.current?.focus() }, [])
  useEffect(() => {
    if (!isActive) return
    const onKey = (event: KeyboardEvent) => { if (event.key === 'Escape') close.current() }
    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [isActive])

  const typeLabel = `Object types (${types.length}/${schemaObjectTypes.length})`
  const tabs: [OptionsTab, string][] = native ? [['types', typeLabel], ['script', 'Script options']] : [['rules', 'Comparison rules'], ['script', 'Script options'], ['types', typeLabel], ['names', `Ignored names (${nameOverrides.length})`], ['presets','Presets']]
  return <div className="schema-options-panel" role="dialog" aria-label="Schema Compare options" id="schema-compare-options">
    <div className="schema-options-heading">
      <div role="tablist" aria-label="Options sections">
        {tabs.map(([id, text], index) => <button key={id} ref={index === 0 ? first : undefined} type="button" role="tab" id={`schema-options-tab-${id}`} aria-selected={tab === id} aria-controls={`schema-options-${id}`}
          tabIndex={tab === id ? 0 : -1} onClick={() => setTab(id)}
          onKeyDown={event => { if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') { const next = tabs[(index + (event.key === 'ArrowRight' ? 1 : tabs.length - 1)) % tabs.length][0]; setTab(next); document.getElementById(`schema-options-tab-${next}`)?.focus() } }}>{text}</button>)}
      </div>
      <button type="button" className="schema-icon-button" onClick={onClose} aria-label="Close options" title="Close · Escape"><Icon name="close" /></button>
    </div>
    <div className="schema-options-body" role="tabpanel" id={`schema-options-${tab}`} aria-labelledby={`schema-options-tab-${tab}`}>
      {tab === 'presets' && <ComparisonPresets types={types} options={options} disabled={busy} onApply={(types,options)=>{setIncludedObjectTypes(()=>types);setOptions(()=>options)}}/>}
      {tab === 'rules' && <>
        <p className="hint">Rules decide what counts as a difference. Changing one marks the results out of date until you compare again.</p>
        <SchemaCompareOptionsFields options={options} setOptions={setOptions} />
      </>}
      {tab === 'script' && <>
        <p className="hint">How the update script is written. This does not change what counts as a difference, so building the script again is enough after changing it.</p>
        <div className="schema-option-list">
          <label className="schema-toggle"><input type="checkbox" checked={!!options.blockOnPossibleDataLoss} onChange={event => setOptions(current => ({ ...current, blockOnPossibleDataLoss: event.target.checked }))} /> Block the update if data loss might occur</label>
          {native ? <p className="hint">This blocks scripts that drop a table or column, even when the table is empty.</p> : <>
          <p className="hint">The script opens with a check that stops it, before anything has changed, when a table it drops holds rows. Empty the table or turn this off to drop it. The application's runner stops at the first failing batch; in another tool, run the script with stop on error turned on.</p>
          <p className="hint">To have the script rebuild tables through a temporary copy so their columns follow the source order, turn on <strong>Match source column order</strong> under Comparison rules. Rows, identity, keys, indexes, defaults, triggers, extended properties and permissions are carried over; a table using a feature the rebuild cannot reproduce stops the script with an explanation.</p>
          </>}
        </div>
      </>}
      {tab === 'types' && <>
        <p className="hint">Only the checked object types are read from the databases and compared.</p>
        <div className="schema-option-list">
          <label className="schema-toggle"><input type="checkbox" checked={types.length === schemaObjectTypes.length} onChange={event => setIncludedObjectTypes(() => event.target.checked ? schemaObjectTypes.map(([value]) => value) : [])} /> Include all object types</label>
          {schemaObjectTypes.map(([value, text]) => <label className="schema-toggle" key={value}><input type="checkbox" checked={types.includes(value)} onChange={event => setIncludedObjectTypes(current => event.target.checked ? [...current, value] : current.filter(item => item !== value))} /> Include {text}</label>)}
        </div>
      </>}
      {tab === 'names' && <>
        <p className="hint">SQL Server generates names such as <span className="kbd">PK__Orders__3213E83F…</span> for unnamed constraints, so the same constraint has a different name in every database. Names listed here are ignored by every comparison and update script, for all users. Remove one to compare its real name again.</p>
        {nameOverrides.length === 0
          ? <p className="hint">Nothing ignored yet. When a table differs only by auto-generated constraint names, use <strong>Ignore</strong> in the notice above its diff.</p>
          : <ul className="schema-name-override-list">
            {nameOverrides.map(item => <li key={item.id}>
              <span className="schema-name-override-table">{item.schema ? `${item.schema}.` : ''}{item.table}</span>
              <code>{item.constraintName}</code>
              <span className="schema-name-override-meta">{item.createdBy} · {new Date(item.createdAt).toLocaleDateString()}</span>
              <button type="button" className="schema-tool" disabled={busy} onClick={() => onRemoveOverride(item.id)} aria-label={`Stop ignoring ${item.constraintName} on ${item.table}`}>Remove</button>
            </li>)}
          </ul>}
      </>}
    </div>
    <p className="schema-options-footer">Object types and comparison rules are saved to your account preferences.</p>
  </div>
}
