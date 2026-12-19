import { useEffect, useMemo, useState } from 'react'
import * as api from '../api'
import { engineNames } from '../connections'
import { schemaTypesFor, schemaObjectTypes } from '../schemaObjectTypes'
import OperationLoader from '../components/OperationLoader'
import { errorMessage } from '../errors'

export default function SchemaSnapshotsPage({ onCompare }: { onCompare: (snapshotId: string) => void }) {
  const [targets, setTargets] = useState<api.Target[]>([])
  const [snapshots, setSnapshots] = useState<api.SchemaSnapshotSummary[]>([])
  const [targetId, setTargetId] = useState('')
  const [environment, setEnvironment] = useState('')
  const [description, setDescription] = useState('')
  const [types, setTypes] = useState<string[]>(schemaObjectTypes.map(([value]) => value))
  const [capturing, setCapturing] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => { api.listTargets().then(items => { setTargets(items); setTargetId(items[0]?.id || '') }) }, [])
  useEffect(() => { refresh() }, [])

  function refresh() { api.listSchemaSnapshots().then(setSnapshots).catch(exception => setError(errorMessage(exception, 'Could not load schema snapshots.'))) }

  const available = schemaTypesFor(targets.find(t => t.id === targetId)?.engine)
  const selectedTypes = available.map(([value]) => value).filter(value => types.includes(value))
  const knownEnvironments = useMemo(() => Array.from(new Set(snapshots.map(s => s.environment))).sort(), [snapshots])

  async function capture() {
    if (!targetId || !environment.trim()) return
    setCapturing(true); setError('')
    try {
      await api.createSchemaSnapshot({ targetId, environment: environment.trim(), description: description.trim() || undefined, objectTypes: selectedTypes })
      setDescription('')
      refresh()
    } catch (exception) { setError(errorMessage(exception, 'Could not capture schema snapshot.')) }
    finally { setCapturing(false) }
  }

  async function remove(id: string) {
    try { await api.deleteSchemaSnapshot(id); refresh() }
    catch (exception) { setError(errorMessage(exception, 'Could not delete snapshot.')) }
  }

  return <div className="card schema-snapshots">
    <h2>Schema Snapshots</h2>
    <p className="hint">Pull a connection's schema and store it as a versioned dump — tag it with an environment and description, then reuse it later as a baseline to compare against a live database or as the source to deploy to a new one.</p>

    <section className="schema-snapshot-capture">
      <h3>Capture a snapshot</h3>
      <div className="schema-snapshot-form">
        <label>Connection <select className="select" value={targetId} onChange={event => setTargetId(event.target.value)}>
          <option value="">Choose a connection…</option>
          {targets.map(target => <option key={target.id} value={target.id}>{target.name}{target.engine && target.engine !== 'sqlserver' && ' · ' + engineNames[target.engine]}</option>)}
        </select></label>
        <label>Environment
          <input className="input" list="schema-snapshot-environments" value={environment} onChange={event => setEnvironment(event.target.value)} placeholder="e.g. Prod, QA" />
          <datalist id="schema-snapshot-environments">{knownEnvironments.map(env => <option key={env} value={env} />)}</datalist>
        </label>
        <label>Description <input className="input" value={description} onChange={event => setDescription(event.target.value)} placeholder="Optional notes (e.g. before release 4.2)" /></label>
      </div>
      <div className="schema-option-list">
        <label className="schema-toggle"><input type="checkbox" checked={selectedTypes.length === available.length} onChange={event => setTypes(event.target.checked ? schemaObjectTypes.map(([value]) => value) : [])} /> All object types</label>
        {available.map(([value, text]) => <label className="schema-toggle" key={value}><input type="checkbox" checked={types.includes(value)} onChange={event => setTypes(current => event.target.checked ? [...current, value] : current.filter(item => item !== value))} /> {text}</label>)}
      </div>
      <button className="btn" onClick={capture} disabled={capturing || !targetId || !environment.trim() || !selectedTypes.length}>{capturing ? 'Capturing…' : 'Capture snapshot'}</button>
      {capturing && <OperationLoader message="Capturing schema snapshot. This can take a while for large databases." />}
      {error && <p className="error-message">{error}</p>}
    </section>

    <section className="schema-snapshot-list">
      <h3>Stored snapshots</h3>
      {!snapshots.length ? <p className="hint">No snapshots captured yet.</p> : <table className="table">
        <thead><tr><th>Connection</th><th>Environment</th><th>Description</th><th>Objects</th><th>Captured by</th><th>Captured at</th><th></th></tr></thead>
        <tbody>{snapshots.map(s => <tr key={s.id}>
          <td>{s.sourceTargetName}{s.engine && s.engine !== 'sqlserver' && ' · ' + engineNames[s.engine]}</td>
          <td>{s.environment}</td>
          <td>{s.description || <span className="hint">—</span>}</td>
          <td>{s.objectCount}</td>
          <td>{s.capturedBy}</td>
          <td>{new Date(s.createdAt).toLocaleString()}</td>
          <td className="button-row">
            <button className="btn nav-button" onClick={() => onCompare(s.id)}>Compare…</button>
            <button className="btn nav-button" onClick={() => remove(s.id)}>Delete</button>
          </td>
        </tr>)}</tbody>
      </table>}
    </section>
  </div>
}
