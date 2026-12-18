import { useEffect, useState } from 'react'
import * as api from '../api'
import ScopedInbox from './ScopedInbox'
import { errorMessage } from '../errors'

const eventLabels: Record<string, string> = {
  ApprovalRequested: 'Approval needed', DeploymentScheduled: 'Deployment scheduled', DeploymentFinished: 'Apply or rollback finished',
  DeploymentRejected: 'Deployment rejected', DeploymentCancelled: 'Deployment cancelled', SchemaPollingFailed: 'Git Sync failed', OutOfBandChange: 'Change outside SQL Deploy',
}

// Notifications are set up by whoever runs the server (see docs/notifications.md), so
// this card reports what is configured and lets an approver send a test message. It
// never shows or accepts the webhook address or mail credentials.
export default function NotificationSettings() {
  const [status, setStatus] = useState<api.NotificationStatus>()
  const [error, setError] = useState('')
  const [testing, setTesting] = useState(false)
  const [result, setResult] = useState<api.NotificationTestResult>()
  const [testError, setTestError] = useState('')

  useEffect(() => {
    let active = true
    api.getNotificationStatus().then(s => { if (active) setStatus(s) })
      .catch(e => { if (active) setError(errorMessage(e, 'Could not read notification settings.')) })
    return () => { active = false }
  }, [])

  async function sendTest() {
    setTesting(true); setResult(undefined); setTestError('')
    try { setResult(await api.sendTestNotification()) }
    catch (e) { setTestError(e instanceof Error && e.message ? e.message : 'The test could not be sent. Only platform administrators can send a test message.') }
    finally { setTesting(false) }
  }

  const configured = !!status && (status.webhook || status.email)
  return <div className="notification-settings">
    <ScopedInbox/>
    <h3>Legacy server channels</h3><p className="hint">Server channels receive Legacy workspace alerts. Personal and project subscriptions above deliver only activity you can currently access.</p>
    {error && <p className="error-message" role="alert">{error}</p>}
    {status && <>
      <ul className="notification-channels" aria-label="Notification channels">
        <li><span className={`fleet-chip ${status.webhook ? 'Applied' : 'Orphaned'}`}>{status.webhook ? `✓ Chat webhook (${status.webhookFormat})` : 'Chat webhook: not set up'}</span></li>
        <li><span className={`fleet-chip ${status.email ? 'Applied' : 'Orphaned'}`}>{status.email ? '✓ Email' : 'Email: not set up'}</span></li>
      </ul>
      {configured
        ? <p className="notification-events">Sends: {status.events.map(event => eventLabels[event] ?? event).join(', ')}.{!status.baseUrl && ' Messages have no link back here because no base address is configured.'}</p>
        : <p className="hint">Nothing is set up, so no notifications are sent. Ask whoever hosts SQL Deploy to configure a webhook or mail server.</p>}
      <div className="button-row"><button className="btn nav-button" onClick={() => void sendTest()} disabled={testing || !configured}>{testing ? 'Sending…' : 'Send a test notification'}</button></div>
    </>}
    {result && <p className={result.sent ? 'success-message' : 'error-message'} role="status">
      {result.sent ? `Test sent by ${result.channels.join(' and ')}.` : `Test failed: ${result.errors.join('; ')}`}
    </p>}
    {testError && <p className="error-message" role="alert">{testError}</p>}
  </div>
}
