import { useState } from 'react'
import * as api from '../api'
import { errorMessage } from '../errors'

// Pause, resume and cancel for a queued or running deployment. The server
// decides who may act (detail.canControl); everyone who can see the run sees
// that a pause or cancellation was requested and by whom.
export default function DeploymentControls({ detail, onChanged }: { detail: api.DeploymentDetail, onChanged: (next: api.DeploymentDetail) => void }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const observing=detail.status==='Observing',awaiting=detail.status==='AwaitingRelease'
  if (detail.status !== 'Queued' && detail.status !== 'Running' && !observing && !awaiting) return null
  const cancelling = !!detail.cancellationRequestedAtUtc
  const paused = !!detail.pauseRequestedAtUtc

  async function run(action: () => Promise<unknown>) {
    setBusy(true); setError('')
    try { await action(); onChanged(await api.getDeployment(detail.id)) }
    catch (exception) { setError(errorMessage(exception, 'The request failed.')) }
    finally { setBusy(false) }
  }
  function cancel() {
    const reason = window.prompt(observing || awaiting?'Cancel this cohort and its later stages? Reason (optional):':'Cancel this deployment? The active command is stopped, and the run may then need reconciliation. Reason (optional):')
    if (reason === null) return
    void run(() => api.cancelDeployment(detail.id, reason || undefined))
  }

  return <section className="deployment-controls" aria-label="Execution controls">
    {observing && <p role="status">Observing the preceding cohort until {detail.observationUntilUtc?new Date(detail.observationUntilUtc).toLocaleString():'its reviewed interval ends'}. No SQL starts on this cohort during observation.</p>}
    {awaiting && <p role="status">This cohort awaits manual release in Pipelines, followed by its required approval.</p>}
    {cancelling && <p className="hint" role="status">Cancellation requested{detail.cancellationRequestedBy ? ` by ${detail.cancellationRequestedBy}` : ''}. The active command is being stopped. Inspect the final status and step journal before submitting another request.</p>}
    {paused && !cancelling && <p className="hint" role="status">Pause requested{detail.pauseRequestedBy ? ` by ${detail.pauseRequestedBy}` : ''}. {observing || awaiting?'The next cohort waits for manual release after its observation interval.':'Each connection stops before its next migration; SQL already running continues. A paused run keeps its database locks until it is resumed or cancelled.'}</p>}
    {detail.canControl && !cancelling && <div className="button-row">
      {!awaiting && (paused
        ? <button className="btn nav-button" disabled={busy} onClick={() => void run(() => api.resumeDeployment(detail.id))}>Resume</button>
        : <button className="btn nav-button" disabled={busy} onClick={() => void run(() => api.pauseDeployment(detail.id))}>Pause</button>)}
      <button className="btn btn-danger" disabled={busy} onClick={cancel}>Cancel deployment</button>
    </div>}
    {error && <p className="error-message" role="alert">{error}</p>}
  </section>
}
