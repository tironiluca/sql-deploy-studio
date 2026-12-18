import { useEffect, useState } from 'react'
import type * as api from '../../api'
import { bulkMetadataUpdates, maxBulkScripts, maxBulkStep } from '../../migrationEditor'
import type { MigrationMetadataUpdate } from '../../migrationEditor'

type Props = {
  items: api.MigrationFile[]
  selected: string[]
  // How many selected scripts the current filter hides.
  hiddenCount: number
  busy: boolean
  // The list is loading or failed to load, so actions on the selection are not safe yet.
  unavailable: boolean
  // Resolves true once the update was saved, so the editor can close and its ticks reset.
  onSave: (updates: MigrationMetadataUpdate[]) => Promise<boolean>
  onClear: () => void
  onOpenSelected: () => void
}

const noFields = { topic:false, releaseVersion:false, step:false }

// Actions on the selected scripts: open them in Deploy, or set topic, version group or step on all at once.
// It stays mounted while nothing is selected; the typed values then survive, but the editor closes and its ticks reset.
export default function MigrationBulkMetadata({ items, selected, hiddenCount, busy, unavailable, onSave, onClear, onOpenSelected }: Props) {
  const [bulk,setBulk] = useState({topic:'',releaseVersion:'',step:0})
  const [fields,setFields] = useState(noFields)
  const [sequential,setSequential] = useState(false)
  const [open,setOpen] = useState(false)
  const reset = () => { setOpen(false); setFields(noFields); setSequential(false) }

  useEffect(() => { if (!selected.length) reset() }, [selected.length])
  if (!selected.length) return null

  const canSave = !busy && !unavailable && selected.length<=maxBulkScripts
    && Object.values(fields).some(Boolean) && (!fields.step || (Number.isInteger(bulk.step) && bulk.step>=0 && bulk.step<=maxBulkStep))
  async function save() {
    if (await onSave(bulkMetadataUpdates(items, selected, fields, bulk, sequential))) reset()
  }

  return <section className="migration-bulk" aria-label="Bulk migration metadata">
    <div className="migration-selection-bar">
      <div className="migration-selection-count" aria-live="polite"><strong>{selected.length} {selected.length===1?'migration':'migrations'} selected</strong>
        {hiddenCount>0 && <span className="hint">{hiddenCount} hidden by filter · actions include all selected scripts</span>}
      </div>
      <div className="migration-actions">
        <button className="btn" disabled={busy || unavailable} onClick={onOpenSelected}>Open selected in Deploy</button>
        <button className="btn nav-button" disabled={busy || unavailable} aria-expanded={open} aria-controls="migration-bulk-fields" onClick={()=>setOpen(!open)}>{open?'Hide metadata editor':'Edit metadata'}</button>
        <button className="btn nav-button" disabled={busy} onClick={onClear}>Clear selection</button>
      </div>
    </div>
    <div id="migration-bulk-fields" className="migration-bulk-fields" hidden={!open}>
    <p className="hint">Check the fields to update for all {selected.length} selected {selected.length===1?'script':'scripts'}. Blank values clear a group; unchecked fields keep their saved values.</p>
    <div className="migration-metadata-fields">
      <div><label><input type="checkbox" checked={fields.topic} disabled={busy} onChange={e=>setFields({...fields,topic:e.target.checked})}/> Set topic</label><input className="input" aria-label="Bulk topic" maxLength={100} disabled={busy || !fields.topic} value={bulk.topic} onChange={e=>setBulk({...bulk,topic:e.target.value})}/></div>
      <div><label><input type="checkbox" checked={fields.releaseVersion} disabled={busy} onChange={e=>setFields({...fields,releaseVersion:e.target.checked})}/> Set version group</label><input className="input" aria-label="Bulk version group" maxLength={100} disabled={busy || !fields.releaseVersion} value={bulk.releaseVersion} onChange={e=>setBulk({...bulk,releaseVersion:e.target.value})}/></div>
      <div><label><input type="checkbox" checked={fields.step} disabled={busy} onChange={e=>setFields({...fields,step:e.target.checked})}/> Set step</label><input className="input" aria-label="Bulk step" type="number" min={0} max={maxBulkStep} disabled={busy || !fields.step} value={bulk.step} onChange={e=>setBulk({...bulk,step:e.target.valueAsNumber})}/></div>
    </div>
    <div className="migration-bulk-footer"><label><input type="checkbox" disabled={busy || !fields.step} checked={sequential} onChange={e=>setSequential(e.target.checked)}/> Assign consecutive steps from this number in current list order</label>
      <button className="btn" disabled={!canSave} onClick={()=>void save()}>{busy?'Saving…':'Save selected metadata'}</button></div>
    {selected.length>maxBulkScripts && <p className="error-message">Select at most {maxBulkScripts} scripts per metadata update.</p>}
    </div>
  </section>
}
