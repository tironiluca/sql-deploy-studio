import { useState } from 'react'
import type { SchemaCompareOptions } from '../../api'
import { useAccountPreference } from '../../useAccountPreference'
import { normalizeComparisonPresets, type ComparisonPreset } from '../../sql/comparisonPresets'

const empty:ComparisonPreset[]=[]
export default function ComparisonPresets({types,options,onApply,disabled}:{types:string[],options:SchemaCompareOptions,onApply:(types:string[],options:SchemaCompareOptions)=>void,disabled:boolean}) {
  const {value:presets,setValue:setPresets,ready,error}=useAccountPreference('schema-compare-presets',empty,normalizeComparisonPresets)
  const [id,setId]=useState(''),[name,setName]=useState(''),[message,setMessage]=useState('')
  const current=presets.find(p=>p.id===id)
  const blocked=disabled || !ready || !!error
  function save() {
    const trimmed=name.trim()
    if (presets.some(p=>p.id!==id && p.name.toLowerCase()===trimmed.toLowerCase())) {setMessage('A preset already has this name. Select it to replace it.');return}
    const next=normalizeComparisonPresets([{id:id || crypto.randomUUID(),name:trimmed,objectTypes:types,options}])[0]
    if(!next){setMessage('Use a preset name of at most 100 characters and a default schema of at most 128 characters.');return}
    setPresets(items=>[...items.filter(p=>p.id!==next.id),next]);setId(next.id);setMessage('Preset updated in your account preferences.')
  }
  return <div className="comparison-presets">
    <p className="hint">Named presets belong to your account and work across workspaces. They contain object types and comparison rules. Database selections, drop selections and shared ignored names are separate.</p>
    <label>Comparison preset<select className="select" aria-label="Comparison preset" disabled={blocked} value={id} onChange={e=>{const preset=presets.find(p=>p.id===e.target.value);setId(e.target.value);setName(preset?.name ?? '');setMessage('')}}><option value="">New preset</option>{presets.map(p=><option key={p.id} value={p.id}>{p.name}</option>)}</select></label>
    <label>Preset name<input className="input" disabled={blocked} maxLength={100} value={name} onChange={e=>setName(e.target.value)}/></label>
    <div className="actions">
      <button className="btn" disabled={blocked || !name.trim() || (!current && presets.length>=25)} onClick={save}>{current?'Replace preset with current settings':'Save current settings as preset'}</button>
      <button className="btn nav-button" disabled={blocked || !current} onClick={()=>{if(current){onApply([...current.objectTypes],{...current.options});setMessage('Preset applied. Compare again to refresh results.')}}}>Apply preset</button>
      <button className="btn nav-button" disabled={blocked || !current} onClick={()=>{setPresets(items=>items.filter(p=>p.id!==id));setId('');setName('');setMessage('Preset removed from your account preferences.')}}>Delete preset</button>
    </div>
    {message && <p role="status">{message}</p>}{error && <p role="alert">{error} Reload before changing presets.</p>}
  </div>
}
