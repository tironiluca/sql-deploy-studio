import { useCallback, useEffect, useMemo, useState } from 'react'
import * as api from '../../api'
import OperationLoader from '../../components/OperationLoader'
import OrphanedHistoryCleanup from '../../components/OrphanedHistoryCleanup'
import { useWorkspacePermission } from '../../workspace'
import { filterTargets, pendingVersions, stateHelp, stateLabels, stateSymbols, summarizeStatus, withoutOrphanedMigrations } from '../../fleet'
import { errorMessage } from '../../errors'


function cellTitle(state: api.MigrationState, cell?: api.MigrationCell) {
  const when = cell?.appliedAt ? ` ${new Date(cell.appliedAt).toLocaleString()}` : ''
  const who = cell?.appliedBy ? ` by ${cell.appliedBy}` : ''
  return state === 'Pending' ? stateHelp.Pending : `${stateLabels[state]}${when}${who}. ${stateHelp[state]}`
}

export default function FleetStatus({ onDeployVersions }: { onDeployVersions?: (versions: string[]) => void }) {
  const [rawReport, setReport] = useState<api.MigrationStatusReport>()
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [filter, setFilter] = useState('')
  const [onlyAttention, setOnlyAttention] = useState(false)
  const [showOrphaned, setShowOrphaned] = useState(false)
  const [cleanupTarget, setCleanupTarget] = useState<{targetId:string,targetName:string}>()
  const [cleanupMessage, setCleanupMessage] = useState('')
  const canDeploy = useWorkspacePermission('Deploy')
  const canQuery = useWorkspacePermission('Query')
  const canClear = canDeploy && canQuery

  const refresh = useCallback(async () => {
    setLoading(true); setError('')
    try { setReport(await api.getMigrationStatus()) }
    catch (e) { setError(errorMessage(e)) }
    finally { setLoading(false) }
  }, [])
  useEffect(() => { void refresh() }, [refresh])

  const report = useMemo(() => rawReport && (showOrphaned ? rawReport : withoutOrphanedMigrations(rawReport)), [rawReport, showOrphaned])
  const rows = useMemo(() => report ? filterTargets(report.targets, filter, onlyAttention) : [], [report, filter, onlyAttention])
  const summary = useMemo(() => report ? summarizeStatus(report) : undefined, [report])
  const toDeploy = useMemo(() => report ? pendingVersions(report, rows) : [], [report, rows])
  const orphanedTargets = useMemo(() => new Set(rawReport?.targets.filter(target => !target.error && target.orphaned > 0).map(target => target.targetId)), [rawReport])

  return <section aria-labelledby="fleet-status-heading">
    <h3 id="fleet-status-heading">Migration status</h3>
    <p className="hint">Which migrations each connection has applied, read from its <code>dbo.__schema_migrations</code> table. Reading status changes nothing. Clearing orphaned history requires a preview and confirmation.</p>
    <div className="fleet-toolbar">
      <label>Search connections <input className="input" placeholder="Name or tag…" value={filter} onChange={event => setFilter(event.target.value)} /></label>
      <label className="schema-toggle"><input type="checkbox" checked={onlyAttention} onChange={event => setOnlyAttention(event.target.checked)} /> Only connections needing attention</label>
      <label className="schema-toggle"><input type="checkbox" checked={showOrphaned} onChange={event => setShowOrphaned(event.target.checked)} /> Show orphaned scripts</label>
      <button className="btn nav-button" onClick={() => void refresh()} disabled={loading}>{loading ? 'Reading…' : 'Refresh'}</button>
      {onDeployVersions && <button className="btn" disabled={!toDeploy.length} onClick={() => onDeployVersions(toDeploy)}
        title="Opens the Deploy page with these migrations selected">Deploy {toDeploy.length} pending migration{toDeploy.length === 1 ? '' : 's'}…</button>}
    </div>
    {cleanupTarget && <OrphanedHistoryCleanup key={cleanupTarget.targetId} {...cleanupTarget} onClose={() => setCleanupTarget(undefined)} onDeleted={count => {
      setCleanupMessage(`Deleted ${count} orphaned history ${count === 1 ? 'entry' : 'entries'} from ${cleanupTarget.targetName}.`)
      setCleanupTarget(undefined); void refresh()
    }} />}
    {cleanupMessage && <p className="hint" role="status">{cleanupMessage}</p>}
    {loading && !report && <OperationLoader message="Reading migration history from every connection…" />}
    {error && <p className="error-message" role="alert">{error} <button className="btn nav-button" onClick={() => void refresh()}>Retry</button></p>}
    {summary && report && <>
      <ul className="fleet-summary" aria-label="Summary">
        <li><strong>{summary.connections}</strong> connection{summary.connections === 1 ? '' : 's'}</li>
        <li className="ok"><strong>{summary.upToDate}</strong> up to date</li>
        <li className="warn"><strong>{summary.withPending}</strong> with pending</li>
        <li className="err"><strong>{summary.withDrift}</strong> with drift</li>
        <li className="muted"><strong>{summary.unreachable}</strong> unreachable</li>
      </ul>
      <ul className="fleet-legend" aria-label="Legend">
        {(Object.keys(stateLabels) as api.MigrationState[]).filter(state => showOrphaned || state !== 'Orphaned').map(state => <li key={state} title={stateHelp[state]}><span className={`fleet-chip ${state}`}>{stateSymbols[state]} {stateLabels[state]}</span></li>)}
      </ul>
      {!report.migrations.length && !orphanedTargets.size ? <p className="hint">There are no migration files yet. Add one on the Deploy page.</p>
        : !rows.length ? <p className="hint">No connections match.</p>
        : <div className="fleet-matrix-wrap" role="region" aria-label="Migration status by connection" tabIndex={0}>
          <table className="fleet-matrix">
            <thead><tr>
              <th scope="col" className="fleet-sticky">Connection</th>
              {report.migrations.map(m => <th scope="col" key={m.version} title={m.file || 'No migration file has this version'}>
                <span className="fleet-version">{m.version}</span>
                {m.missingFile ? <small>no file</small> : !m.hasDown && <small>no Down</small>}
                {m.duplicate && <small>duplicate</small>}
              </th>)}
            </tr></thead>
            <tbody>{rows.map(target => <tr key={target.targetId}>
              <th scope="row" className="fleet-sticky">
                <span className="fleet-target">{target.targetName}</span>
                {canClear && orphanedTargets.has(target.targetId) && <button type="button" className="btn nav-button fleet-cleanup-action" disabled={loading || !!cleanupTarget} onClick={() => {
                  setCleanupMessage(''); setCleanupTarget({targetId:target.targetId,targetName:target.targetName})
                }}>Clear orphaned history…</button>}
                {!!target.tags.length && <span className="fleet-tags">{target.tags.map(tag => <span key={tag} className="badge">{tag}</span>)}</span>}
                {!target.error && !target.hasHistoryTable && <small className="hint">Never deployed to</small>}
              </th>
              {target.error
                ? <td className="fleet-error" colSpan={Math.max(report.migrations.length, 1)}><span className="error-message">Could not read: {target.error}</span></td>
                : report.migrations.map(m => {
                  const cell = target.cells[m.version]
                  return cell
                    ? <td key={m.version} className={`fleet-cell ${cell.state}`} title={cellTitle(cell.state, cell)}><span aria-hidden="true">{stateSymbols[cell.state]}</span> <span className="fleet-cell-text">{stateLabels[cell.state]}</span></td>
                    : <td key={m.version} className="fleet-cell none" aria-label="Not applicable">—</td>
                })}
            </tr>)}</tbody>
          </table>
        </div>}
      <p className="hint">Generated {new Date(report.generatedAt).toLocaleString()}. A migration shown as Drifted was edited after it was applied; ship a new migration instead of editing an applied one.</p>
    </>}
  </section>
}
