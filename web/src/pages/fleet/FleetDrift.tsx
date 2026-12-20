import { useEffect, useState } from 'react'
import { engineNames } from '../../connections'
import * as api from '../../api'
import OperationLoader from '../../components/OperationLoader'
import { errorMessage } from '../../errors'

const parseTags = (text: string) => text.split(',').map(tag => tag.trim()).filter(Boolean)

export default function FleetDrift() {
  const [snapshots, setSnapshots] = useState<api.SchemaSnapshotSummary[]>([])
  const [snapshotId, setSnapshotId] = useState('')
  const [tags, setTags] = useState('')
  const [report, setReport] = useState<api.SchemaDriftReport>()
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    let active = true
    api.listSchemaSnapshots().then(list => { if (active) setSnapshots(list) }).catch(e => { if (active) setError(errorMessage(e)) })
    return () => { active = false }
  }, [])

  async function run() {
    setLoading(true); setError(''); setReport(undefined)
    try { setReport(await api.getSchemaDrift({ snapshotId, tags: parseTags(tags) })) }
    catch (e) { setError(errorMessage(e)) }
    finally { setLoading(false) }
  }

  return <section aria-labelledby="fleet-drift-heading">
    <h3 id="fleet-drift-heading">Schema drift from a baseline</h3>
    <p className="hint">Pick a stored snapshot as the standard, then see which connections have objects missing, extra, or defined differently. Capture a baseline first on the Schema Snapshots page. Nothing is changed on any connection. PostgreSQL and MySQL compare exact definitions. SQL Server uses the default rules and your ignored constraint names.</p>
    <div className="fleet-toolbar">
      <label>Baseline snapshot <select className="select" value={snapshotId} onChange={event => { setSnapshotId(event.target.value); setReport(undefined) }}>
        <option value="">Choose a snapshot…</option>
        {snapshots.map(s => <option key={s.id} value={s.id}>{s.sourceTargetName}{s.engine && s.engine !== 'sqlserver' && ' · ' + engineNames[s.engine]} · {s.environment}{s.description ? ` — ${s.description}` : ''} ({new Date(s.createdAt).toLocaleDateString()})</option>)}
      </select></label>
      <label>Only connections tagged <input className="input" placeholder="e.g. PROD, EU (blank = all)" value={tags} onChange={event => setTags(event.target.value)} /></label>
      <button className="btn" onClick={() => void run()} disabled={loading || !snapshotId}>{loading ? 'Comparing…' : 'Run drift report'}</button>
    </div>
    {!snapshots.length && !error && <p className="hint">There are no snapshots yet. Capture one on the Schema Snapshots page.</p>}
    {loading && <OperationLoader message="Reading the schema of every connection…" />}
    {error && <p className="error-message" role="alert">{error}</p>}
    {report && <>
      <p className="hint">Baseline {report.snapshotLabel}: {report.baselineObjectCount} object{report.baselineObjectCount === 1 ? '' : 's'} ({report.objectTypes.join(', ')}). {report.targets.filter(t => !t.error && t.inSync).length} of {report.targets.length} connection{report.targets.length === 1 ? '' : 's'} in sync. Generated {new Date(report.generatedAt).toLocaleString()}.</p>
      <div className="fleet-matrix-wrap" role="region" aria-label="Drift by connection" tabIndex={0}>
        <table className="table fleet-drift-table">
          <thead><tr><th scope="col">Connection</th><th scope="col">Result</th><th scope="col">Different</th><th scope="col">Missing</th><th scope="col">Extra</th><th scope="col">Objects</th></tr></thead>
          <tbody>{report.targets.map(target => <tr key={target.targetId}>
            <th scope="row">{target.targetName}{target.tags.map(tag => <span key={tag} className="badge fleet-inline-badge">{tag}</span>)}</th>
            {target.error ? <td colSpan={5}><span className="error-message">Could not read: {target.error}</span></td> : <>
              <td><span className={`fleet-chip ${target.inSync ? 'Applied' : 'Drifted'}`}>{target.inSync ? '✓ In sync' : '⚠ Drifted'}</span></td>
              <td>{target.different}</td><td>{target.missing}</td><td>{target.extra}</td>
              <td>{target.objects.length ? <details>
                <summary>{target.objects.length}{target.objectsTruncated ? '+' : ''} object{target.objects.length === 1 ? '' : 's'}</summary>
                <ul className="fleet-object-list">{target.objects.map(object => <li key={object.key}><span className={`fleet-chip ${object.status}`}>{object.status}</span> <code>{object.key.split('|').slice(0, 3).join(' · ')}</code></li>)}</ul>
                {target.objectsTruncated && <p className="hint">Showing the first {target.objects.length}. Counts above are complete.</p>}
              </details> : <span className="hint">—</span>}</td>
            </>}
          </tr>)}</tbody>
        </table>
      </div>
      <p className="hint"><strong>Missing</strong>: in the baseline but absent from the connection. <strong>Extra</strong>: on the connection but not in the baseline. <strong>Different</strong>: on both with different definitions. Use Schema Compare, with the snapshot as the source, to see and script the differences.</p>
    </>}
  </section>
}
