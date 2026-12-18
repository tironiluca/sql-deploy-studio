import { useEffect, useState } from 'react'
import { listSchemaPollingQueue, type SchemaPollingQueueItem } from '../api'
import { errorMessage } from '../errors'
import SchemaPollingRunActions, { type RunControls } from './SchemaPollingRunActions'

const refreshInterval = 5000
const stages:Record<string,string> = {
  Capturing:'Capturing schema', CaptureRetry:'Capture retry', Pending:'Queued for Git', Publishing:'Publishing to Git', Pushing:'Pushing to Git',
}

export default function SchemaPollingQueue({ refreshKey, onHistory, controls }:{ refreshKey:number, onHistory:(taskId:string) => void, controls?:RunControls }) {
  const [runs, setRuns] = useState<SchemaPollingQueueItem[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [manualRefresh, setManualRefresh] = useState(0)

  useEffect(() => {
    const request = new AbortController()
    let timer:ReturnType<typeof setTimeout>
    async function poll() {
      try {
        const data = await listSchemaPollingQueue(request.signal)
        if (!request.signal.aborted) { setRuns(data); setError('') }
      } catch (exception) {
        if (!request.signal.aborted) setError(errorMessage(exception, 'Could not load the job queue.'))
      } finally {
        if (!request.signal.aborted) {
          setLoading(false)
          timer = setTimeout(poll, refreshInterval)
        }
      }
    }
    poll()
    return () => { request.abort(); clearTimeout(timer) }
  }, [refreshKey, manualRefresh])

  return <section className="git-sync-queue" aria-labelledby="git-sync-queue-title">
    <div className="git-sync-heading">
      <div><h3 id="git-sync-queue-title">Job queue{runs.length ? ` (${runs.length})` : ''}</h3><p className="hint">Updates every 5 seconds</p></div>
      <button className="btn nav-button" disabled={loading} onClick={() => { setLoading(true); setManualRefresh(value => value + 1) }}>Refresh queue</button>
    </div>
    {error && <p className="error-message" role="alert">{error}{runs.length > 0 && ' Showing the last update.'}</p>}
    {!runs.length ? <p className="hint">{loading ? 'Loading job queue…' : error ? 'Job queue unavailable.' : 'No active jobs.'}</p> :
      <div className="schema-polling-table-wrap" role="region" aria-label="Active Git Sync jobs" tabIndex={0}>
        <table className="table git-sync-queue-table">
          <thead><tr><th scope="col">Task</th><th scope="col">Stage</th><th scope="col">Started</th><th scope="col">Next attempt</th><th scope="col">Attempts</th>{controls && <th scope="col">Actions</th>}</tr></thead>
          <tbody>{runs.map(run => {
            const queuedCapture = run.status === 'Capturing' && !run.captureAttemptCount
            const retrying = run.status === 'CaptureRetry' || run.status === 'Pending' && (!!run.error || run.attemptCount > 0)
            const stage = queuedCapture ? 'Queued for capture' : run.status === 'Pending' && retrying ? 'Git retry' : stages[run.status] || run.status
            const next = retrying && run.retryAtUtc ? new Date(run.retryAtUtc).toLocaleString() : run.status === 'Pending' || queuedCapture ? 'When available' : '—'
            return <tr key={run.id}>
              <th scope="row"><button type="button" className="git-sync-queue-task" title={`Open run history for ${run.taskName}`} onClick={() => onHistory(run.taskId)}>{run.taskName}</button><small>{run.connectionName === run.taskName ? run.branch : `${run.connectionName} · ${run.branch}`}</small></th>
              <td><span className={`git-sync-badge ${run.status}`}>{stage}</span>{run.error && <details className="git-sync-run-error"><summary>Retry reason</summary><p>{run.error}</p></details>}</td>
              <td>{new Date(run.startedAtUtc).toLocaleString()}</td>
              <td>{next}</td>
              <td>{run.captureAttemptCount ?? 0} capture · {run.attemptCount} Git</td>
              {controls && <td><SchemaPollingRunActions run={run} controls={controls} /></td>}
            </tr>
          })}</tbody>
        </table>
      </div>}
  </section>
}
