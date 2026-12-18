import { useEffect, useRef, useState } from 'react'
import * as api from '../api'
import { errorMessage } from '../errors'

export default function OrphanedHistoryCleanup({ targetId, targetName, onClose, onDeleted }: {
  targetId:string, targetName:string, onClose:()=>void, onDeleted:(count:number)=>void
}) {
  const [preview, setPreview] = useState<api.OrphanedHistoryPreview>()
  const [selected, setSelected] = useState<string[]>([])
  const [confirmed, setConfirmed] = useState(false)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [reload, setReload] = useState(0)
  const submitting = useRef(false)
  const heading = useRef<HTMLHeadingElement>(null)

  useEffect(() => { heading.current?.focus() }, [])

  useEffect(() => {
    let active = true
    setLoading(true); setError(''); setPreview(undefined); setSelected([]); setConfirmed(false)
    api.getOrphanedHistory(targetId).then(result => {
      if (!active) return
      setPreview(result); setSelected(result.entries.map(entry => entry.version))
    }).catch(e => { if (active) setError(errorMessage(e, 'Could not preview orphaned history.')) })
      .finally(() => { if (active) setLoading(false) })
    return () => { active = false }
  }, [targetId, reload])

  async function remove() {
    if (!preview || !confirmed || !selected.length || submitting.current) return
    submitting.current = true; setBusy(true); setError('')
    try {
      const entries = preview.entries.filter(entry => selected.includes(entry.version)).map(({ version, revision }) => ({ version, revision }))
      const result = await api.deleteOrphanedHistory(targetId, entries)
      onDeleted(result.deletedVersions.length)
    } catch (e) {
      setError(errorMessage(e, 'Could not delete orphaned history.'))
      setConfirmed(false); setPreview(undefined); setSelected([])
    } finally { submitting.current = false; setBusy(false) }
  }

  return <section className="fleet-cleanup" aria-labelledby="fleet-cleanup-heading">
    <h4 id="fleet-cleanup-heading" ref={heading} tabIndex={-1}>Clear orphaned history — {preview?.targetName ?? targetName}</h4>
    <p>This permanently deletes the selected records from <code>dbo.__schema_migrations</code> on this connection. Application tables, application data, and deployment logs are retained. If a deleted script is restored, it will be pending and can run again.</p>
    {loading && <p className="hint">Reading orphaned history…</p>}
    {preview && <fieldset disabled={busy || loading}>
      <legend>History entries to delete</legend>
      {!preview.entries.length ? <p className="hint">No orphaned history remains on this connection.</p> : <>
        <div className="fleet-cleanup-entries">{preview.entries.map(entry => <label key={entry.version}>
          <input type="checkbox" checked={selected.includes(entry.version)} onChange={event => {
            setSelected(current => event.target.checked ? [...current, entry.version] : current.filter(version => version !== entry.version))
            setConfirmed(false)
          }} />
          <span><strong>{entry.version}</strong><small className="hint">{entry.appliedAt ? new Date(entry.appliedAt).toLocaleString() : 'Unknown application date'}{entry.appliedBy ? ` · ${entry.appliedBy}` : ''}</small></span>
        </label>)}</div>
        <label className="schema-toggle"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} /> I understand this deletes history and restored scripts may run again.</label>
      </>}
    </fieldset>}
    {error && <p className="error-message" role="alert">{error}</p>}
    <div className="button-row">
      <button type="button" className="btn nav-button" disabled={busy} onClick={onClose}>Cancel cleanup</button>
      <button type="button" className="btn nav-button" disabled={busy || loading} onClick={() => setReload(value => value + 1)}>Refresh preview</button>
      <button type="button" className="btn" disabled={busy || loading || !preview || !selected.length || !confirmed} onClick={() => void remove()}>{busy ? 'Deleting history…' : 'Confirm delete history'}</button>
    </div>
  </section>
}
