import type { MigrationFinding, MigrationState, MigrationStatusReport, MigrationTargetStatus } from './api'

// Pure helpers behind the Fleet page, scheduling and static-check displays.
// Kept free of React so they can be unit-tested with plain `node --test`.

export const stateLabels: Record<MigrationState, string> = {
  Applied: 'Applied', Pending: 'Pending', Drifted: 'Drifted', Orphaned: 'Orphaned',
}
// Shown next to the colour so the matrix never relies on colour alone.
export const stateSymbols: Record<MigrationState, string> = { Applied: '✓', Pending: '…', Drifted: '⚠', Orphaned: '?' }
export const stateHelp: Record<MigrationState, string> = {
  Applied: 'Applied here and the script has not changed since.',
  Pending: 'A migration file this connection has not applied yet.',
  Drifted: 'Applied here, but the script was edited afterwards. The next Apply on this connection stops with "Drift detected".',
  Orphaned: 'Applied here, but no migration file with this version exists any more.',
}

export type FleetSummary = { connections: number, upToDate: number, withPending: number, withDrift: number, unreachable: number }

// Hide missing workspace files without deleting their database history or
// allowing them to affect the visible fleet summary and attention filter.
export function withoutOrphanedMigrations(report: MigrationStatusReport): MigrationStatusReport {
  return {
    ...report,
    migrations: report.migrations.filter(migration => !migration.missingFile),
    targets: report.targets.map(target => ({
      ...target,
      cells: Object.fromEntries(Object.entries(target.cells).filter(([, cell]) => cell.state !== 'Orphaned')),
      orphaned: 0,
    })),
  }
}

// A connection is "up to date" when it is reachable and has nothing pending,
// drifted or orphaned. Unreachable connections are counted separately.
export function summarizeStatus(report: MigrationStatusReport): FleetSummary {
  const summary: FleetSummary = { connections: report.targets.length, upToDate: 0, withPending: 0, withDrift: 0, unreachable: 0 }
  for (const target of report.targets) {
    if (target.error) { summary.unreachable++; continue }
    if (target.pending > 0) summary.withPending++
    if (target.drifted > 0) summary.withDrift++
    if (!needsAttention(target)) summary.upToDate++
  }
  return summary
}

export function needsAttention(target: MigrationTargetStatus): boolean {
  return !!target.error || target.pending > 0 || target.drifted > 0 || target.orphaned > 0
}

// Versions that at least one of the given connections has not applied yet,
// in the report's (ordinal) column order.
export function pendingVersions(report: MigrationStatusReport, targets: MigrationTargetStatus[] = report.targets): string[] {
  return report.migrations
    .filter(column => !column.missingFile && targets.some(target => target.cells[column.version]?.state === 'Pending'))
    .map(column => column.version)
}

export function filterTargets(targets: MigrationTargetStatus[], needle: string, onlyAttention: boolean): MigrationTargetStatus[] {
  const text = needle.trim().toLowerCase()
  return targets.filter(target =>
    (!text || [target.targetName, ...target.tags].some(value => value.toLowerCase().includes(text))) &&
    (!onlyAttention || needsAttention(target)))
}

const severityRank = { High: 3, Warning: 2, Info: 1 } as const
export function worstSeverity(findings: MigrationFinding[]): MigrationFinding['severity'] | undefined {
  return [...findings].sort((a, b) => severityRank[b.severity] - severityRank[a.severity])[0]?.severity
}
export function sortFindings(findings: MigrationFinding[]): MigrationFinding[] {
  return [...findings].sort((a, b) => severityRank[b.severity] - severityRank[a.severity] || (a.line ?? Infinity) - (b.line ?? Infinity))
}
export function countBySeverity(findings: MigrationFinding[]): Record<MigrationFinding['severity'], number> {
  const counts = { High: 0, Warning: 0, Info: 0 }
  for (const finding of findings) counts[finding.severity]++
  return counts
}

const two = (value: number) => String(value).padStart(2, '0')
// The value an <input type="datetime-local"> expects: local time, no zone, minute precision.
export function toLocalInputValue(date: Date): string {
  return `${date.getFullYear()}-${two(date.getMonth() + 1)}-${two(date.getDate())}T${two(date.getHours())}:${two(date.getMinutes())}`
}
// Earliest time offered when scheduling: a minute from now, so the request cannot already be in the past.
export function earliestSchedule(now: Date = new Date()): string {
  return toLocalInputValue(new Date(now.getTime() + 60_000))
}
// A datetime-local value is the user's local time; the API wants an instant (UTC).
export function toUtcIso(localValue: string): string | undefined {
  if (!localValue) return undefined
  const date = new Date(localValue)
  return Number.isNaN(date.getTime()) ? undefined : date.toISOString()
}
export function isFutureSchedule(localValue: string, now: Date = new Date()): boolean {
  const iso = toUtcIso(localValue)
  return !!iso && new Date(iso).getTime() > now.getTime()
}

// Tags that mark a connection as safe to run verification on (the server has the final say).
export function verifyCandidates<T extends { tags: string[] }>(targets: T[], allowedTags: string[]): T[] {
  const allowed = allowedTags.map(tag => tag.toLowerCase())
  return targets.filter(target => target.tags.some(tag => allowed.includes(tag.toLowerCase())))
}
