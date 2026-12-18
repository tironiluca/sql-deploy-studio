import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { MigrationCell, MigrationStatusReport, MigrationTargetStatus } from '../src/api'
import {
  countBySeverity, earliestSchedule, filterTargets, isFutureSchedule, needsAttention, pendingVersions,
  sortFindings, summarizeStatus, toLocalInputValue, toUtcIso, verifyCandidates, worstSeverity, withoutOrphanedMigrations,
} from '../src/fleet'

const cell = (state: MigrationCell['state']): MigrationCell => ({ state })
function target(name: string, cells: Record<string, MigrationCell['state']>, extra: Partial<MigrationTargetStatus> = {}): MigrationTargetStatus {
  const states = Object.values(cells)
  return {
    targetId: name, targetName: name, tags: [], hasHistoryTable: true, error: null,
    cells: Object.fromEntries(Object.entries(cells).map(([version, state]) => [version, cell(state)])),
    applied: states.filter(s => s === 'Applied').length, pending: states.filter(s => s === 'Pending').length,
    drifted: states.filter(s => s === 'Drifted').length, orphaned: states.filter(s => s === 'Orphaned').length, ...extra,
  }
}
const column = (version: string, missingFile = false) => ({ version, file: `${version}_x.sql`, hasDown: true, duplicate: false, missingFile })
const report = (targets: MigrationTargetStatus[], versions = ['0001', '0002']): MigrationStatusReport =>
  ({ migrations: versions.map(v => column(v)), targets, generatedAt: '2026-10-15T09:00:00Z' })

test('summary counts up to date, pending, drifted and unreachable connections separately', () => {
  const summary = summarizeStatus(report([
    target('Dev', { '0001': 'Applied', '0002': 'Applied' }),
    target('QA', { '0001': 'Applied', '0002': 'Pending' }),
    target('Prod', { '0001': 'Drifted', '0002': 'Pending' }),
    target('Down', {}, { error: 'Login failed' }),
  ]))
  assert.deepEqual(summary, { connections: 4, upToDate: 1, withPending: 2, withDrift: 1, unreachable: 1 })
})

test('an orphaned migration needs attention but is not pending or drifted', () => {
  const orphan = target('Old', { '0001': 'Applied', '0000': 'Orphaned' })
  assert.equal(needsAttention(orphan), true)
  assert.deepEqual(summarizeStatus(report([orphan])), { connections: 1, upToDate: 0, withPending: 0, withDrift: 0, unreachable: 0 })
})

test('hiding orphaned scripts clears their columns, summary and attention flags while retaining the original report', () => {
  const original = report([target('Old', { '0001': 'Applied', 'test.sql': 'Orphaned' })], ['0001'])
  original.migrations.push(column('test.sql', true))
  const visible = withoutOrphanedMigrations(original)
  assert.deepEqual(visible.migrations.map(m => m.version), ['0001'])
  assert.deepEqual(Object.keys(visible.targets[0].cells), ['0001'])
  assert.equal(visible.targets[0].orphaned, 0)
  assert.equal(summarizeStatus(visible).upToDate, 1)
  assert.deepEqual(filterTargets(visible.targets, '', true), [])
  assert.equal(original.targets[0].orphaned, 1)
  assert.equal(original.targets[0].cells['test.sql'].state, 'Orphaned')
  assert.equal(original.migrations.length, 2)
})

test('pending versions are the files at least one connection still lacks, in column order', () => {
  const r = report([target('A', { '0001': 'Applied', '0002': 'Pending', '0003': 'Pending' }), target('B', { '0001': 'Pending', '0002': 'Applied', '0003': 'Applied' })], ['0001', '0002', '0003'])
  assert.deepEqual(pendingVersions(r), ['0001', '0002', '0003'])
  assert.deepEqual(pendingVersions(r, [r.targets[1]]), ['0001'])
  r.migrations.push(column('0000', true))
  r.targets[0].cells['0000'] = cell('Pending')
  assert.ok(!pendingVersions(r).includes('0000'), 'a version with no file cannot be deployed')
})

test('filtering matches name or tag and can keep only connections needing attention', () => {
  const targets = [
    target('MES-QA', { '0001': 'Applied' }, { tags: ['QA'] }),
    target('MES-PROD', { '0001': 'Pending' }, { tags: ['PROD', 'EU'] }),
  ]
  assert.deepEqual(filterTargets(targets, 'prod', false).map(t => t.targetName), ['MES-PROD'])
  assert.deepEqual(filterTargets(targets, ' eu ', false).map(t => t.targetName), ['MES-PROD'])
  assert.deepEqual(filterTargets(targets, '', true).map(t => t.targetName), ['MES-PROD'])
  assert.deepEqual(filterTargets(targets, 'mes', false), targets)
})

test('findings sort worst first then by line, and are counted per severity', () => {
  const findings = [
    { severity: 'Info' as const, code: 'A', message: 'a', line: 1 },
    { severity: 'High' as const, code: 'B', message: 'b', line: 9 },
    { severity: 'Warning' as const, code: 'C', message: 'c' },
    { severity: 'High' as const, code: 'D', message: 'd', line: 2 },
  ]
  assert.deepEqual(sortFindings(findings).map(f => f.code), ['D', 'B', 'C', 'A'])
  assert.equal(worstSeverity(findings), 'High')
  assert.equal(worstSeverity([]), undefined)
  assert.deepEqual(countBySeverity(findings), { High: 2, Warning: 1, Info: 1 })
})

test('a local datetime value converts to the matching UTC instant', () => {
  const local = new Date(2026, 9, 16, 22, 30)
  assert.equal(toLocalInputValue(local), '2026-10-16T22:30')
  assert.equal(toUtcIso('2026-10-16T22:30'), local.toISOString())
  assert.equal(toUtcIso(''), undefined)
  assert.equal(toUtcIso('not a date'), undefined)
})

test('the earliest schedule is a minute out and only a future time counts as scheduled', () => {
  const now = new Date(2026, 9, 15, 9, 0, 30)
  assert.equal(earliestSchedule(now), '2026-10-15T09:01')
  assert.equal(isFutureSchedule('2026-10-15T09:05', now), true)
  assert.equal(isFutureSchedule('2026-10-15T08:59', now), false)
  assert.equal(isFutureSchedule('', now), false)
})

test('only connections carrying an allowed tag are offered for verification', () => {
  const targets = [{ name: 'a', tags: ['Prod'] }, { name: 'b', tags: ['sandbox'] }, { name: 'c', tags: [] }, { name: 'd', tags: ['X', 'SCRATCH'] }]
  assert.deepEqual(verifyCandidates(targets, ['SCRATCH', 'SANDBOX']).map(t => t.name), ['b', 'd'])
  assert.deepEqual(verifyCandidates(targets, []), [])
})
