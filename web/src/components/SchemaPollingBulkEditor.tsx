import { useEffect, useState, type FormEvent } from 'react'
import type * as api from '../api'
import SchemaCompareOptionsFields from './SchemaCompareOptionsFields'
import SchemaPollingObjectTypesFields from './SchemaPollingObjectTypesFields'
import { useSqlPreferences } from '../sql/preferences'

type Props = {
  tasks:api.SchemaPollingTask[]
  hiddenCount:number
  busy:boolean
  running:boolean
  unavailable:boolean
  defaultOptions:api.SchemaPollingOptions
  onClear:() => void
  onRun:() => void
  onSave:(settings:api.SchemaPollingBulkSettings) => Promise<boolean>
}

const noFields = { interval:false, enabled:false, objectTypes:false, comparison:false, constraintNames:false }

export default function SchemaPollingBulkEditor({ tasks, hiddenCount, busy, running, unavailable, defaultOptions, onClear, onRun, onSave }:Props) {
  const { preferences } = useSqlPreferences()
  const [open, setOpen] = useState(false)
  const [fields, setFields] = useState(noFields)
  const [interval, setInterval] = useState(60)
  const [enabled, setEnabled] = useState(true)
  const [options, setOptions] = useState(defaultOptions)
  const reset = () => { setOpen(false); setFields(noFields) }
  useEffect(() => { if (!tasks.length) reset() }, [tasks.length])
  if (!tasks.length) return null

  function edit() {
    if (!open) {
      const first = tasks[0]
      setInterval(first.pollIntervalMinutes); setEnabled(first.enabled); setOptions(first.options || defaultOptions)
      setFields(noFields)
    }
    setOpen(!open)
  }
  const validInterval = !fields.interval || (Number.isInteger(interval) && interval >= 15)
  const validScope = !fields.objectTypes || options.objectTypes.length > 0
  const validComparison = !fields.comparison || !options.comparison.ignoreDefaultSchemaQualifiers || !!options.comparison.defaultSchema.trim()
  const canSave = !busy && !unavailable && Object.values(fields).some(Boolean) && validInterval && validScope && validComparison
  async function save(event:FormEvent) {
    event.preventDefault()
    if (!canSave) return
    const settings:api.SchemaPollingBulkSettings = {}
    if (fields.interval) settings.pollIntervalMinutes = interval
    if (fields.enabled) settings.enabled = enabled
    if (fields.objectTypes) settings.objectTypes = options.objectTypes
    if (fields.comparison) settings.comparison = options.comparison
    if (fields.constraintNames) settings.ignoreDefaultConstraintNames = options.ignoreDefaultConstraintNames
    if (await onSave(settings)) reset()
  }

  return <section className="git-sync-bulk" aria-label="Bulk Git Sync settings">
    <div className="git-sync-heading">
      <div aria-live="polite"><strong>{tasks.length} {tasks.length === 1 ? 'task' : 'tasks'} selected</strong>
        {hiddenCount > 0 && <p className="hint">{hiddenCount} hidden by filter · actions include all selected tasks</p>}
      </div>
      <div className="button-row">
        <button className="btn" disabled={busy || unavailable} onClick={onRun}>{running ? 'Queuing selected tasks…' : 'Run selected now'}</button>
        <button className="btn nav-button" disabled={busy || unavailable} onClick={edit} aria-expanded={open} aria-controls="git-sync-bulk-form">{open ? 'Hide bulk editor' : 'Edit selected settings'}</button>
        <button className="btn nav-button" disabled={busy} onClick={onClear}>Clear selection</button>
      </div>
    </div>
    {open && <form id="git-sync-bulk-form" onSubmit={save} aria-label="Edit selected Git Sync settings">
      <p className="hint">Check each setting to apply to all {tasks.length} selected tasks. Unchecked settings keep each task’s saved values. Initial values come from the first selected task by name.</p>
      <fieldset className="git-sync-fields" disabled={busy || unavailable}>
        <div className="git-sync-bulk-grid">
          <div className="git-sync-bulk-setting">
            <label className="schema-toggle"><input type="checkbox" checked={fields.interval} onChange={event => setFields(f => ({ ...f, interval:event.target.checked }))} /> Set capture interval</label>
            <label className="git-sync-bulk-input">Capture interval (minutes)<input className="input" type="number" min={15} step={1} required disabled={!fields.interval} value={interval || ''} onChange={event => setInterval(Number(event.target.value))} /></label>
            <p className="hint">At least 15 minutes.</p>
          </div>
          <div className="git-sync-bulk-setting">
            <label className="schema-toggle"><input type="checkbox" checked={fields.enabled} onChange={event => setFields(f => ({ ...f, enabled:event.target.checked }))} /> Set automatic capture schedule</label>
            <label className="schema-toggle"><input type="checkbox" disabled={!fields.enabled} checked={enabled} onChange={event => setEnabled(event.target.checked)} /> Schedule automatic captures</label>
          </div>
          <div className="git-sync-bulk-setting">
            <label className="schema-toggle"><input type="checkbox" checked={fields.objectTypes} onChange={event => setFields(f => ({ ...f, objectTypes:event.target.checked }))} /> Set included object types</label>
            <fieldset className="git-sync-fields" disabled={!fields.objectTypes}>
              <SchemaPollingObjectTypesFields objectTypes={options.objectTypes} onChange={objectTypes => setOptions(current => ({ ...current, objectTypes }))} />
              <p className="hint">Excluded object types are removed from each task’s Git folder on the next capture.</p>
            </fieldset>
          </div>
          <div className="git-sync-bulk-setting">
            <label className="schema-toggle"><input type="checkbox" checked={fields.comparison} onChange={event => setFields(f => ({ ...f, comparison:event.target.checked }))} /> Set comparison ignore rules</label>
            <fieldset className="git-sync-fields" disabled={!fields.comparison}>
              <SchemaCompareOptionsFields options={options.comparison} setOptions={update => setOptions(current => ({ ...current, comparison:update(current.comparison) }))} />
            </fieldset>
          </div>
          <div className="git-sync-bulk-setting">
            <label className="schema-toggle"><input type="checkbox" checked={fields.constraintNames} onChange={event => setFields(f => ({ ...f, constraintNames:event.target.checked }))} /> Set DEFAULT constraint name handling</label>
            <label className="schema-toggle"><input type="checkbox" disabled={!fields.constraintNames} checked={options.ignoreDefaultConstraintNames} onChange={event => setOptions(current => ({ ...current, ignoreDefaultConstraintNames:event.target.checked }))} /> Omit DEFAULT constraint names</label>
          </div>
        </div>
        <div className="button-row git-sync-form-actions">
          <button className="btn" type="submit" disabled={!canSave}>{busy ? 'Saving…' : 'Save selected settings'}</button>
          <button className="btn nav-button" type="button" disabled={!fields.objectTypes && !fields.comparison} onClick={() => setOptions(current => ({ ...current,
            ...(fields.objectTypes ? { objectTypes:[...preferences.schemaCompare.includedObjectTypes] } : {}),
            ...(fields.comparison ? { comparison:{ ...preferences.schemaCompare.options } } : {})
          }))}>Use Schema Compare settings</button>
          <button className="btn nav-button" type="button" onClick={reset}>Cancel</button>
        </div>
        {!validInterval && <p className="error-message" role="alert">The interval must be a whole number of at least 15 minutes.</p>}
        {!validScope && <p className="error-message" role="alert">Choose at least one schema object type.</p>}
        {!validComparison && <p className="error-message" role="alert">Enter the default schema name to ignore its qualifiers.</p>}
      </fieldset>
    </form>}
  </section>
}
