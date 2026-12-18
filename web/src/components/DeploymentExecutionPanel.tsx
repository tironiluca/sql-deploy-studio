import { useEffect, useRef, useState, type ReactNode } from 'react'
import type { DeploymentDetail, DeploymentTargetStatus } from '../api'
import { ConnectionLabel } from './ConnectionContext'
import DeploymentControls from './DeploymentControls'
import LogReplay from './LogReplay'

export function statusColor(status: string) {
  if (status === 'Succeeded') return 'var(--ok)'
  if (['Failed', 'RollbackFailed', 'Rejected'].includes(status)) return 'var(--err)'
  if (['NeedsReconciliation', 'PartiallyApplied', 'RolledBack', 'PendingApproval', 'Paused'].includes(status)) return 'var(--warn)'
  if (['Queued', 'Running', 'Scheduled', 'Observing', 'AwaitingRelease'].includes(status)) return 'var(--accent)'
  return 'var(--muted)'
}

const needsAttention = (status: string) => ['Failed', 'NeedsReconciliation', 'PartiallyApplied', 'RollbackFailed'].includes(status)
const activeStatuses = new Set(['Queued', 'Running', 'Observing', 'AwaitingRelease'])
const tabs = [['connections', 'Connections'], ['logs', 'Logs'], ['evidence', 'Review & evidence'], ['recovery', 'Recovery']] as const
type PanelTab = typeof tabs[number][0]

export default function DeploymentExecutionPanel({ detail, reconnect, evidence, recovery, onChanged, onOpenApprovals }: {
  detail: DeploymentDetail, reconnect: number, evidence: ReactNode, recovery: ReactNode,
  onChanged: (next: DeploymentDetail) => void, onOpenApprovals: () => void,
}) {
  const [tab, setTab] = useState<PanelTab>('connections')
  const [visited, setVisited] = useState<Set<PanelTab>>(new Set(['connections']))
  const [attentionOnly, setAttentionOnly] = useState(false)
  const [serverFilter, setServerFilter] = useState('')
  const [level, setLevel] = useState('')
  const [search, setSearch] = useState('')
  const [follow, setFollow] = useState(true)
  const logRef = useRef<HTMLPreElement>(null)
  const contentRef = useRef<HTMLDivElement>(null)
  const tabRefs = useRef<Partial<Record<PanelTab, HTMLButtonElement | null>>>({})
  const succeeded = detail.targets.filter(target => target.status === 'Succeeded').length
  const attention = detail.targets.filter(target => needsAttention(target.status)).length
  const active = detail.targets.filter(target => ['Queued', 'Running', 'Paused'].includes(target.status)).length
  const remaining = detail.targets.length - succeeded - attention - active
  const visibleTargets = detail.targets.filter(target => !attentionOnly || needsAttention(target.status))
  const serverNames = [...new Map([...detail.targets.map(target => [target.targetId, target.targetName] as const), ...detail.logs.map(log => [log.targetId, log.targetName] as const)]).entries()]
  const servers = serverNames.map(([id, name]) => {
    const context = detail.targets.find(target => target.targetId === id)?.connectionContext
    const label = serverNames.some(([otherId, otherName]) => otherId !== id && otherName === name)
      ? `${name} · ${context?.server || id}${context?.database ? ` / ${context.database}` : ''}` : name
    return { id, label }
  }).sort((a, b) => a.label.localeCompare(b.label))
  const levels = [...new Set(detail.logs.map(log => log.level))].sort()
  const visibleLogs = detail.logs.filter(log => (!serverFilter || log.targetId === serverFilter) && (!level || log.level === level)
    && (!search || `${log.message} ${log.targetName} ${log.level}`.toLowerCase().includes(search.toLowerCase())))
  const live = activeStatuses.has(detail.status)

  function selectTab(next: PanelTab) {
    if (next !== tab && contentRef.current) contentRef.current.scrollTop = 0
    setTab(next)
    setVisited(previous => previous.has(next) ? previous : new Set([...previous, next]))
  }

  useEffect(() => {
    if (tab === 'logs' && follow && logRef.current) logRef.current.scrollTop = logRef.current.scrollHeight
  }, [tab, follow, detail.logs, serverFilter, level, search])

  return <section className="execution-panel" aria-label="Deployment execution">
    <header className="execution-header">
      <div className="execution-title-row">
        <h3>{detail.mode} — <span className="badge" style={{ color: statusColor(detail.status), borderColor: statusColor(detail.status) }}>{detail.status}</span></h3>
        {live && <span className="execution-live">Live updates</span>}
      </div>
      <p className="execution-meta">Requested by <strong>{detail.requestedBy}</strong>{detail.approvedBy && <> · approved by <strong>{detail.approvedBy}</strong></>}</p>
      <p className="execution-meta">{new Date(detail.createdAt).toLocaleString()} · {detail.versions.length} migration{detail.versions.length === 1 ? '' : 's'} · {detail.targets.length} connection{detail.targets.length === 1 ? '' : 's'}</p>
      {detail.rejectedBy && <p className="execution-meta">Rejected by {detail.rejectedBy}{detail.rejectionReason ? `: ${detail.rejectionReason}` : ''}</p>}
      {detail.status === 'PendingApproval' && <div className="execution-notice">
        <p>This request is awaiting approval{detail.scheduledForUtc && <>; once approved it starts at <span className="scheduled-for">{new Date(detail.scheduledForUtc).toLocaleString()}</span></>}.</p>
        <button className="btn" onClick={onOpenApprovals}>Review approval</button>
      </div>}
      {detail.status === 'Scheduled' && <div className="execution-notice"><p>Approved. Starts automatically at {detail.scheduledForUtc ? new Date(detail.scheduledForUtc).toLocaleString() : 'the scheduled time'}.</p><button className="btn nav-button" onClick={onOpenApprovals}>Manage schedule</button></div>}
      {detail.status === 'Cancelled' && <p className="execution-meta">Cancelled{detail.cancelledBy ? ` by ${detail.cancelledBy}` : ''}{detail.cancelledAt ? ` at ${new Date(detail.cancelledAt).toLocaleString()}` : ''}{detail.cancelReason ? `: ${detail.cancelReason}` : ''}</p>}
      <DeploymentControls detail={detail} onChanged={onChanged} />
    </header>

    <div className="execution-tabs" role="tablist" aria-label="Deployment details">
      {tabs.map(([id, label], index) => <button key={id} ref={element => { tabRefs.current[id] = element }} id={`execution-tab-${id}`} role="tab" aria-selected={tab === id} aria-controls={`execution-content-${id}`} tabIndex={tab === id ? 0 : -1}
        onClick={() => selectTab(id)} onKeyDown={event => {
          let next = index
          if (event.key === 'ArrowRight') next = (index + 1) % tabs.length
          else if (event.key === 'ArrowLeft') next = (index + tabs.length - 1) % tabs.length
          else if (event.key === 'Home') next = 0
          else if (event.key === 'End') next = tabs.length - 1
          else return
          event.preventDefault(); selectTab(tabs[next][0]); tabRefs.current[tabs[next][0]]?.focus()
        }}>{label}{id === 'recovery' && needsAttention(detail.status) && <span className="execution-attention-dot" aria-label="Review needed" />}</button>)}
    </div>

    <div className="execution-content" ref={contentRef}>
      {needsAttention(detail.status) && <div className="execution-warning" role="alert">
        <div><strong>{detail.status === 'NeedsReconciliation' ? 'Database review required' : 'Review the execution outcome'}</strong>
          <p>{detail.status === 'NeedsReconciliation' ? 'Execution was interrupted. SQL may have committed. Reconcile database state and migration history before creating another request. This run will not retry automatically, and later pipeline stages remain blocked.' : 'Inspect connection results and the migration step journal before creating another request.'}</p></div>
        {tab !== 'recovery' && <button className="btn nav-button" onClick={() => { selectTab('recovery'); tabRefs.current.recovery?.focus() }}>Review recovery</button>}
      </div>}

      <section id="execution-content-connections" role="tabpanel" aria-labelledby="execution-tab-connections" hidden={tab !== 'connections'} tabIndex={0}>
        <div className="execution-counts" aria-label="Connection outcomes">
          <div><strong style={{ color: 'var(--ok)' }}>{succeeded}</strong><span>Succeeded</span></div>
          <div><strong style={{ color: attention ? 'var(--warn)' : undefined }}>{attention}</strong><span>Need attention</span></div>
          <div><strong>{active}</strong><span>Queued / active</span></div>
          <div><strong>{remaining}</strong><span>Other / pending</span></div>
        </div>
        <div className="execution-section-heading"><h4>Connection results</h4>{(attention > 0 || attentionOnly) && <label><input type="checkbox" checked={attentionOnly} onChange={event => setAttentionOnly(event.target.checked)} /> Needs attention only</label>}</div>
        <ul className="execution-targets">
          {visibleTargets.map(target => <li key={target.targetId} className={needsAttention(target.status) ? 'needs-attention' : ''}>
            <div className="execution-target-heading"><strong><ConnectionLabel name={target.targetName} context={target.connectionContext} /></strong><span className="badge" style={{ color: statusColor(target.status), borderColor: statusColor(target.status) }}>{target.status}</span></div>
            <div className="execution-target-footer"><span><TargetTime label="Started" value={target.startedAt} /><TargetTime label="Finished" value={target.finishedAt} /></span><button className="btn nav-button" aria-label={`View logs for ${target.targetName}`} onClick={() => { setServerFilter(target.targetId); setLevel(''); setSearch(''); selectTab('logs'); tabRefs.current.logs?.focus() }}>View logs</button></div>
            {target.message && <p className="execution-target-message">{target.message}</p>}
          </li>)}
        </ul>
        {!visibleTargets.length && <p className="hint">{attentionOnly ? 'No connections currently need attention.' : 'No connection results recorded yet.'}</p>}
      </section>

      <section id="execution-content-logs" className="execution-logs" role="tabpanel" aria-labelledby="execution-tab-logs" hidden={tab !== 'logs'} tabIndex={0}>
        <div className="execution-log-filters">
          <label>Log server<select className="select" aria-label="Log server" value={serverFilter} onChange={event => setServerFilter(event.target.value)}><option value="">All servers</option>{servers.map(({ id, label }) => <option key={id} value={id}>{label}</option>)}</select></label>
          <label>Log level<select className="select" aria-label="Log level" value={level} onChange={event => setLevel(event.target.value)}><option value="">All levels</option>{levels.map(value => <option key={value} value={value}>{value}</option>)}</select></label>
          <label className="execution-log-search">Search logs<input type="search" className="input" placeholder="Filter messages…" value={search} onChange={event => setSearch(event.target.value)} /></label>
        </div>
        <div className="execution-log-meta"><span>{visibleLogs.length} of {detail.logs.length} entries</span><label><input type="checkbox" checked={follow} onChange={event => setFollow(event.target.checked)} /> Follow latest</label></div>
        {detail.logsTruncated && <p className="hint">Showing the latest {detail.logs.length} log entries; earlier entries are kept but not displayed.</p>}
        <pre className="log execution-log" ref={logRef} aria-label="Deployment logs" tabIndex={0} onScroll={event => {
          const element = event.currentTarget
          if (element.scrollHeight - element.scrollTop - element.clientHeight > 32) setFollow(false)
        }}>{visibleLogs.length ? visibleLogs.map((log, index) => <span key={index} className={['error', 'warn', 'warning'].includes(log.level.toLowerCase()) ? `log-${log.level.toLowerCase()}` : undefined}>[{new Date(log.timestamp).toLocaleTimeString()}] [<ConnectionLabel name={log.targetName} context={detail.targets.find(target => target.targetId === log.targetId)?.connectionContext} />] [{log.level}] {log.message}{'\n'}</span>) : detail.logs.length ? 'No log entries match these filters.' : 'No log entries recorded yet.'}</pre>
        {visited.has('logs') && <LogReplay deploymentId={detail.id} reconnect={reconnect} />}
      </section>

      <section id="execution-content-evidence" className="execution-evidence" role="tabpanel" aria-labelledby="execution-tab-evidence" hidden={tab !== 'evidence'} tabIndex={0}>
        <h4>Approval and execution evidence</h4><p className="hint">Review the frozen release, approved plan, validation results, and captured SQL for this request.</p>
        {visited.has('evidence') && evidence}
      </section>
      <section id="execution-content-recovery" className="execution-recovery-panel" role="tabpanel" aria-labelledby="execution-tab-recovery" hidden={tab !== 'recovery'} tabIndex={0}>
        <h4>Execution and recovery</h4><p className="hint">Inspect attempts and migration outcomes. Record reconciliation after reviewing database state.</p>
        {visited.has('recovery') && recovery}
      </section>
    </div>
  </section>
}

function TargetTime({ label, value }: { label: string, value?: DeploymentTargetStatus['startedAt'] }) {
  return <span className="execution-target-time">{label} <time dateTime={value} title={value ? new Date(value).toLocaleString() : undefined}>{value ? new Date(value).toLocaleTimeString() : '—'}</time></span>
}
