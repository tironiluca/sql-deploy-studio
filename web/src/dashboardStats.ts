// Pure helpers behind the Dashboard charts. Kept free of React so they can be
// unit-tested with plain `node --test`. Every state is given a symbol and a
// label as well as a tone, so the charts never rely on colour alone.

export type Tone = 'ok' | 'warn' | 'err' | 'info' | 'idle'

export type DashboardRun = { id: string, status: string, mode: string, requestedBy: string, createdAtUtc: string }
export type DashboardProfile = { id: string, name: string, status: string, checkedAtUtc?: string }
export type DashboardConnection = { id: string, name: string, profiles: DashboardProfile[] }
export type DashboardCredential = { id: string, name: string, disabled: boolean, expired: boolean, expiresAtUtc?: string | null }
export type DashboardDrift = { id: string, addedCount: number, changedCount: number, removedCount: number, detectedAtUtc: string }
export type DashboardWindow = { startUtc: string, endUtc: string }
export type DashboardMaintenance = { environment: string, maintenanceWindows: DashboardWindow[], freezes: DashboardWindow[] }
export type DashboardCapture = { id: string, targetId: string, alias?: string, enabled: boolean, lastStatus?: string | null, stale: boolean }
export type DashboardSandbox = { id: string, status: string, phase: string, quarantined: boolean }

export type DashboardScope = {
  workspaceId: string, name: string, generatedAtUtc?: string,
  approvals: { id: string, mode: string, requestedBy: string, createdAtUtc: string }[],
  recentRuns: DashboardRun[],
  failedChecks: { id: string, assertionId: string, phase: string, status: string }[],
  staleSnapshots: { id: string, sourceTargetName: string, environment: string, createdAtUtc: string }[],
  captures: DashboardCapture[], driftSignals: DashboardDrift[], connections: DashboardConnection[],
  expiringCredentials: DashboardCredential[], maintenance: DashboardMaintenance[], sandboxes: DashboardSandbox[],
  truncated: Record<string, boolean>,
}

export type Slice = { key: string, label: string, symbol: string, tone: Tone, count: number }

const DAY = 86_400_000

// ---- Recent runs -----------------------------------------------------------

type OutcomeKey = 'succeeded' | 'failed' | 'waiting' | 'active' | 'stopped'
const outcomes: Record<OutcomeKey, Omit<Slice, 'count'>> = {
  succeeded: { key: 'succeeded', label: 'Succeeded', symbol: '✓', tone: 'ok' },
  failed: { key: 'failed', label: 'Failed or needs reconciliation', symbol: '✕', tone: 'err' },
  waiting: { key: 'waiting', label: 'Awaiting approval', symbol: '…', tone: 'warn' },
  active: { key: 'active', label: 'In progress', symbol: '▶', tone: 'info' },
  stopped: { key: 'stopped', label: 'Stopped or other', symbol: '○', tone: 'idle' },
}
const outcomeByStatus: Record<string, OutcomeKey> = {
  Succeeded: 'succeeded',
  Failed: 'failed', RollbackFailed: 'failed', PartiallyApplied: 'failed', NeedsReconciliation: 'failed',
  PendingApproval: 'waiting', Blocked: 'waiting',
  Running: 'active', Queued: 'active', Scheduled: 'active', Observing: 'active', AwaitingRelease: 'active',
}

export function runOutcome(status: string): Omit<Slice, 'count'> {
  return outcomes[outcomeByStatus[status] ?? 'stopped']
}

export type RunSummary = { total: number, slices: Slice[], finished: number, succeeded: number, rate: number | null }

// `rate` is the share of finished runs (succeeded or failed) that succeeded; cancelled,
// rejected and still-open runs say nothing about reliability and are left out of it.
export function summarizeRuns(runs: DashboardRun[]): RunSummary {
  const counts = new Map<OutcomeKey, number>()
  for (const run of runs) {
    const key = outcomeByStatus[run.status] ?? 'stopped'
    counts.set(key, (counts.get(key) ?? 0) + 1)
  }
  const slices = (Object.keys(outcomes) as OutcomeKey[]).filter(key => counts.has(key)).map(key => ({ ...outcomes[key], count: counts.get(key)! }))
  const succeeded = counts.get('succeeded') ?? 0
  const finished = succeeded + (counts.get('failed') ?? 0)
  return { total: runs.length, slices, finished, succeeded, rate: finished ? succeeded / finished : null }
}

// The API returns newest first; a strip reads left to right through time.
export function chronological(runs: DashboardRun[]): DashboardRun[] {
  return [...runs].sort((a, b) => Date.parse(a.createdAtUtc) - Date.parse(b.createdAtUtc))
}

export function rateTone(rate: number | null): Tone {
  return rate === null ? 'idle' : rate >= 0.9 ? 'ok' : rate >= 0.7 ? 'warn' : 'err'
}

export function percent(rate: number | null): string {
  return rate === null ? '–' : `${Math.round(rate * 100)}%`
}

// ---- Connection health -----------------------------------------------------

type HealthKey = 'healthy' | 'attention' | 'failing' | 'idle'
const healthGroups: Record<HealthKey, Omit<Slice, 'count'>> = {
  healthy: { key: 'healthy', label: 'Healthy', symbol: '✓', tone: 'ok' },
  attention: { key: 'attention', label: 'Needs attention', symbol: '⚠', tone: 'warn' },
  failing: { key: 'failing', label: 'Failing', symbol: '✕', tone: 'err' },
  idle: { key: 'idle', label: 'Not current', symbol: '○', tone: 'idle' },
}
// Authentication and permission results do not establish an outage (see the page hint),
// so they are "needs attention" rather than "failing".
const healthByStatus: Record<string, HealthKey> = {
  Healthy: 'healthy',
  AuthenticationFailed: 'attention', PermissionDenied: 'attention', DatabaseOrPermissionUnavailable: 'attention',
  TimedOut: 'failing', Unreachable: 'failing', ProbeFailed: 'failing', Expired: 'failing',
  NeverProbed: 'idle', Stale: 'idle', Disabled: 'idle',
}

export function healthState(status: string): Omit<Slice, 'count'> {
  return healthGroups[healthByStatus[status] ?? 'idle']
}

export function summarizeHealth(connections: DashboardConnection[]): { total: number, slices: Slice[] } {
  const counts = new Map<HealthKey, number>()
  for (const connection of connections) for (const profile of connection.profiles) {
    const key = healthByStatus[profile.status] ?? 'idle'
    counts.set(key, (counts.get(key) ?? 0) + 1)
  }
  const slices = (Object.keys(healthGroups) as HealthKey[]).filter(key => counts.has(key)).map(key => ({ ...healthGroups[key], count: counts.get(key)! }))
  return { total: slices.reduce((sum, slice) => sum + slice.count, 0), slices }
}

// ---- Credentials -----------------------------------------------------------

export const CREDENTIAL_HORIZON_DAYS = 30

export type CredentialMeter = { tone: Tone, symbol: string, fraction: number, daysLeft: number | null, label: string }

// Fill is the share of the 30-day lookahead window still remaining; it shrinks as expiry nears.
export function credentialMeter(credential: DashboardCredential, now: number): CredentialMeter {
  if (credential.disabled) return { tone: 'idle', symbol: '⊘', fraction: 0, daysLeft: null, label: 'Disabled' }
  const expires = credential.expiresAtUtc ? Date.parse(credential.expiresAtUtc) : NaN
  if (credential.expired || (!Number.isNaN(expires) && expires <= now)) return { tone: 'err', symbol: '✕', fraction: 0, daysLeft: 0, label: 'Expired' }
  if (Number.isNaN(expires)) return { tone: 'idle', symbol: '○', fraction: 0, daysLeft: null, label: 'No expiry recorded' }
  const daysLeft = Math.ceil((expires - now) / DAY)
  return {
    tone: daysLeft <= 7 ? 'warn' : 'info', symbol: daysLeft <= 7 ? '⚠' : '◷',
    fraction: Math.min(1, (expires - now) / (CREDENTIAL_HORIZON_DAYS * DAY)), daysLeft,
    label: daysLeft <= 1 ? 'Expires within a day' : `Expires in ${daysLeft} days`,
  }
}

// ---- Drift -----------------------------------------------------------------

export function driftSlices(signal: DashboardDrift): Slice[] {
  return [
    { key: 'added', label: 'added', symbol: '+', tone: 'ok' as Tone, count: signal.addedCount },
    { key: 'changed', label: 'changed', symbol: '~', tone: 'warn' as Tone, count: signal.changedCount },
    { key: 'removed', label: 'removed', symbol: '−', tone: 'err' as Tone, count: signal.removedCount },
  ].filter(slice => slice.count > 0)
}

// ---- Maintenance and freezes -----------------------------------------------

export type Span = { left: number, width: number }
export type Timeline = { start: number, end: number, rows: { environment: string, windows: Span[], freezes: Span[] }[] }

// Lay every window out on one shared axis from `now` to the furthest end (at least a day),
// so rows can be compared. Parts already in the past are clipped; slivers stay visible.
export function maintenanceTimeline(maintenance: DashboardMaintenance[], now: number): Timeline | null {
  const ends = maintenance.flatMap(m => [...m.maintenanceWindows, ...m.freezes]).map(w => Date.parse(w.endUtc)).filter(end => end > now)
  if (!ends.length) return null
  const end = Math.max(now + DAY, ...ends), range = end - now
  const place = (w: DashboardWindow): Span[] => {
    const from = Math.max(Date.parse(w.startUtc), now), to = Date.parse(w.endUtc)
    if (Number.isNaN(from) || Number.isNaN(to) || to <= now) return []
    return [{ left: (from - now) / range * 100, width: Math.max(1.5, (to - from) / range * 100) }]
  }
  return { start: now, end, rows: maintenance.map(m => ({ environment: m.environment, windows: m.maintenanceWindows.flatMap(place), freezes: m.freezes.flatMap(place) })) }
}

// ---- Polling captures and sandboxes ---------------------------------------

export function captureState(capture: DashboardCapture): Omit<Slice, 'count'> {
  if (!capture.enabled) return { key: 'paused', label: 'Paused', symbol: '⏸', tone: 'idle' }
  if (/fail|error/i.test(capture.lastStatus ?? '')) return { key: 'failed', label: 'Last capture failed', symbol: '✕', tone: 'err' }
  if (capture.stale) return { key: 'stale', label: 'Stale', symbol: '⚠', tone: 'warn' }
  if (!capture.lastStatus) return { key: 'never', label: 'Never captured', symbol: '○', tone: 'idle' }
  return { key: 'current', label: 'Current', symbol: '✓', tone: 'ok' }
}

export function sandboxState(sandbox: DashboardSandbox): Omit<Slice, 'count'> {
  return sandbox.quarantined
    ? { key: 'quarantined', label: 'Quarantined', symbol: '⚠', tone: 'warn' }
    : { key: 'ready', label: 'Ready', symbol: '✓', tone: 'ok' }
}

// ---- Headline tiles ---------------------------------------------------------

export type Tile = { key: string, label: string, value: number, tone: Tone, symbol: string, status: string }

export type TileSource = {
  approvals: unknown[], failedChecks: unknown[], captures: { stale: boolean }[], driftSignals: unknown[],
  expiringCredentials: { expired?: boolean }[],
}

// A zero count is always the calm state; a non-zero count takes the severity of what it counts.
export function headlineTiles(scope: TileSource): Tile[] {
  const tile = (key: string, label: string, value: number, tone: Tone): Tile =>
    value === 0 ? { key, label, value, tone: 'ok', symbol: '✓', status: 'All clear' } : { key, label, value, tone, symbol: tone === 'err' ? '✕' : '⚠', status: 'Needs attention' }
  return [
    tile('approvals', 'Awaiting your approval', scope.approvals.length, 'warn'),
    tile('failedChecks', 'Failed checks', scope.failedChecks.length, 'err'),
    tile('stale', 'Stale polling tasks', scope.captures.filter(c => c.stale).length, 'warn'),
    tile('drift', 'Drift signals', scope.driftSignals.length, 'warn'),
    tile('credentials', 'Credentials needing attention', scope.expiringCredentials.length, scope.expiringCredentials.some(c => c.expired) ? 'err' : 'warn'),
  ]
}
