import { test } from 'node:test'
import assert from 'node:assert/strict'
import { captureState, chronological, credentialMeter, driftSlices, headlineTiles, healthState, maintenanceTimeline, percent, rateTone, runOutcome, summarizeHealth, summarizeRuns } from '../src/dashboardStats'

const run = (id: string, status: string, createdAtUtc = '2026-10-20T08:00:00Z') => ({ id, status, mode: 'Apply', requestedBy: 'Author', createdAtUtc })
const NOW = Date.parse('2026-10-21T00:00:00Z')
const DAY = 86_400_000

test('run outcomes group every deployment status and keep unknown ones visible', () => {
  assert.equal(runOutcome('Succeeded').tone, 'ok')
  for (const status of ['Failed', 'RollbackFailed', 'PartiallyApplied', 'NeedsReconciliation']) assert.equal(runOutcome(status).key, 'failed', status)
  for (const status of ['PendingApproval', 'Blocked']) assert.equal(runOutcome(status).key, 'waiting', status)
  for (const status of ['Running', 'Queued', 'Scheduled', 'Observing', 'AwaitingRelease']) assert.equal(runOutcome(status).key, 'active', status)
  for (const status of ['Cancelled', 'Rejected', 'RolledBack', 'SomethingNew']) assert.equal(runOutcome(status).key, 'stopped', status)
})

test('success rate counts only finished runs and slices keep a stable order', () => {
  const summary = summarizeRuns([run('1', 'Succeeded'), run('2', 'Succeeded'), run('3', 'Succeeded'), run('4', 'Failed'), run('5', 'Cancelled'), run('6', 'Queued'), run('7', 'PendingApproval')])
  assert.equal(summary.total, 7)
  assert.equal(summary.finished, 4)
  assert.equal(summary.rate, 0.75)
  assert.deepEqual(summary.slices.map(s => [s.key, s.count]), [['succeeded', 3], ['failed', 1], ['waiting', 1], ['active', 1], ['stopped', 1]])
  const idle = summarizeRuns([run('1', 'Cancelled'), run('2', 'Running')])
  assert.equal(idle.rate, null)
  assert.equal(percent(idle.rate), '–')
  assert.equal(summarizeRuns([]).total, 0)
})

test('rate tone and percentage rounding', () => {
  assert.deepEqual([1, 0.9, 0.89, 0.7, 0.69, 0].map(rateTone), ['ok', 'ok', 'warn', 'warn', 'err', 'err'])
  assert.equal(rateTone(null), 'idle')
  assert.equal(percent(2 / 3), '67%')
})

test('the run strip reads oldest to newest without mutating the API order', () => {
  const runs = [run('new', 'Failed', '2026-10-20T09:00:00Z'), run('old', 'Succeeded', '2026-10-19T09:00:00Z')]
  assert.deepEqual(chronological(runs).map(r => r.id), ['old', 'new'])
  assert.deepEqual(runs.map(r => r.id), ['new', 'old'])
})

test('authentication and permission results are not reported as a failing connection', () => {
  assert.equal(healthState('Healthy').tone, 'ok')
  for (const status of ['AuthenticationFailed', 'PermissionDenied', 'DatabaseOrPermissionUnavailable']) assert.equal(healthState(status).tone, 'warn', status)
  for (const status of ['TimedOut', 'Unreachable', 'ProbeFailed', 'Expired']) assert.equal(healthState(status).tone, 'err', status)
  for (const status of ['NeverProbed', 'Stale', 'Disabled', 'Unknown']) assert.equal(healthState(status).tone, 'idle', status)
  const summary = summarizeHealth([
    { id: 'a', name: 'A', profiles: [{ id: '1', name: 'p1', status: 'Healthy' }, { id: '2', name: 'p2', status: 'PermissionDenied' }] },
    { id: 'b', name: 'B', profiles: [{ id: '3', name: 'p3', status: 'Healthy' }, { id: '4', name: 'p4', status: 'Stale' }] },
    { id: 'c', name: 'C', profiles: [] },
  ])
  assert.equal(summary.total, 4)
  assert.deepEqual(summary.slices.map(s => [s.key, s.count]), [['healthy', 2], ['attention', 1], ['idle', 1]])
})

test('credential meters shrink toward expiry and escalate inside a week', () => {
  const at = (days: number) => new Date(NOW + days * DAY).toISOString()
  const base = { id: 'c', name: 'Credential', disabled: false, expired: false }
  const fresh = credentialMeter({ ...base, expiresAtUtc: at(15) }, NOW)
  assert.deepEqual([fresh.tone, fresh.fraction, fresh.daysLeft, fresh.label], ['info', 0.5, 15, 'Expires in 15 days'])
  const soon = credentialMeter({ ...base, expiresAtUtc: at(3) }, NOW)
  assert.deepEqual([soon.tone, soon.label], ['warn', 'Expires in 3 days'])
  assert.equal(credentialMeter({ ...base, expiresAtUtc: at(0.4) }, NOW).label, 'Expires within a day')
  assert.equal(credentialMeter({ ...base, expiresAtUtc: at(90) }, NOW).fraction, 1)
  assert.deepEqual([credentialMeter({ ...base, expired: true, expiresAtUtc: at(-2) }, NOW).tone, credentialMeter({ ...base, expiresAtUtc: at(-2) }, NOW).label], ['err', 'Expired'])
  assert.deepEqual([credentialMeter({ ...base, disabled: true, expiresAtUtc: at(-2) }, NOW).tone, credentialMeter({ ...base, disabled: true }, NOW).label], ['idle', 'Disabled'])
  assert.equal(credentialMeter({ ...base, expiresAtUtc: null }, NOW).label, 'No expiry recorded')
})

test('drift slices drop empty parts and keep the diff colours', () => {
  const slices = driftSlices({ id: 'd', addedCount: 3, changedCount: 0, removedCount: 1, detectedAtUtc: '2026-10-20T08:00:00Z' })
  assert.deepEqual(slices.map(s => [s.label, s.count, s.tone]), [['added', 3, 'ok'], ['removed', 1, 'err']])
})

test('maintenance timeline shares one axis, clips the past and keeps short windows visible', () => {
  const iso = (days: number) => new Date(NOW + days * DAY).toISOString()
  const timeline = maintenanceTimeline([
    { environment: 'Production', maintenanceWindows: [{ startUtc: iso(-1), endUtc: iso(1) }], freezes: [{ startUtc: iso(5), endUtc: iso(10) }] },
    { environment: '', maintenanceWindows: [{ startUtc: iso(2), endUtc: iso(2.001) }, { startUtc: iso(-5), endUtc: iso(-4) }], freezes: [] },
  ], NOW)!
  assert.equal(timeline.end, NOW + 10 * DAY)
  const [production, unassigned] = timeline.rows
  assert.deepEqual(production.windows, [{ left: 0, width: 10 }])
  assert.deepEqual(production.freezes, [{ left: 50, width: 50 }])
  assert.equal(unassigned.windows.length, 1)
  assert.equal(unassigned.windows[0].width, 1.5)
  assert.equal(maintenanceTimeline([{ environment: 'Dev', maintenanceWindows: [{ startUtc: iso(-3), endUtc: iso(-2) }], freezes: [] }], NOW), null)
  assert.equal(maintenanceTimeline([], NOW), null)
  // A lone short window still gets a one day axis rather than a zero-width one.
  assert.equal(maintenanceTimeline([{ environment: 'Dev', maintenanceWindows: [{ startUtc: iso(0), endUtc: iso(0.1) }], freezes: [] }], NOW)!.end, NOW + DAY)
})

test('capture state prefers paused, then failure, then stale', () => {
  const capture = { id: 'c', targetId: 't', enabled: true, lastStatus: 'Published', stale: false }
  assert.equal(captureState(capture).key, 'current')
  assert.equal(captureState({ ...capture, lastStatus: null }).key, 'never')
  assert.equal(captureState({ ...capture, stale: true }).key, 'stale')
  assert.equal(captureState({ ...capture, lastStatus: 'Failed', stale: true }).key, 'failed')
  assert.equal(captureState({ ...capture, lastStatus: 'Failed', enabled: false }).key, 'paused')
})

test('headline tiles are calm at zero and take the severity of what they count otherwise', () => {
  const empty = { approvals: [], failedChecks: [], captures: [{ stale: false }], driftSignals: [], expiringCredentials: [] }
  assert.ok(headlineTiles(empty).every(t => t.tone === 'ok' && t.value === 0 && t.status === 'All clear'))
  const busy = headlineTiles({ approvals: [{}], failedChecks: [{}, {}], captures: [{ stale: true }, { stale: false }], driftSignals: [{}], expiringCredentials: [{ expired: false }, { expired: true }] })
  assert.deepEqual(busy.map(t => [t.key, t.value, t.tone]), [['approvals', 1, 'warn'], ['failedChecks', 2, 'err'], ['stale', 1, 'warn'], ['drift', 1, 'warn'], ['credentials', 2, 'err']])
  assert.equal(headlineTiles({ ...empty, expiringCredentials: [{ expired: false }] }).at(-1)!.tone, 'warn')
})
