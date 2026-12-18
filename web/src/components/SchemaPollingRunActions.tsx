import { useState } from 'react'
import type { SchemaPollingRun } from '../api'

type Run = Pick<SchemaPollingRun, 'taskId' | 'id' | 'status' | 'attemptCount'>
export type RunControls = {
  busy:boolean
  onAction:(run:Run, action:'cancel' | 'retry') => void
}

export default function SchemaPollingRunActions({ run, controls }:{ run:Run, controls:RunControls }) {
  const [confirm, setConfirm] = useState(false)
  const cancel = ['Capturing', 'CaptureRetry', 'Pending', 'Publishing'].includes(run.status)
  const fresh = run.status === 'Failed' || run.status === 'Cancelled'
  const retry = fresh || run.status === 'CaptureRetry' || (run.status === 'Pending' && run.attemptCount > 0)
  if (!cancel && !retry) return null
  if (cancel && confirm) return <div className="git-sync-run-actions">
    <span>Discard this run and stop its retries? The schedule stays unchanged.</span>
    <button className="btn btn-danger" disabled={controls.busy} onClick={() => { setConfirm(false); controls.onAction(run, 'cancel') }}>Confirm cancel</button>
    <button className="btn nav-button" onClick={() => setConfirm(false)}>Keep run</button>
  </div>
  return <div className="git-sync-run-actions">
    {retry && <button className="btn nav-button" disabled={controls.busy} onClick={() => controls.onAction(run, 'retry')}
      title={fresh ? 'Start a new capture with current task settings' : 'Retry this run without waiting for the next attempt'}>Retry now</button>}
    {cancel && <button className="btn nav-button" disabled={controls.busy} onClick={() => setConfirm(true)}>Cancel run</button>}
  </div>
}
