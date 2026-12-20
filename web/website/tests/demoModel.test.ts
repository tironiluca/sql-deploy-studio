import { test } from 'node:test'
import assert from 'node:assert/strict'
import { compareInventory, engines, environments, initialRollout, migrationScript, querySql, rolloutTransition, schemaDefinition } from '../demo/demoModel'

test('query comparison reuses keyed production algorithm against deterministic samples', () => {
  const result = compareInventory('Development', 'Testing', 'All inventory')
  assert.deepEqual(result.counts, { added:1, removed:1, changed:1, unchanged:2 })
  assert.deepEqual(result.rows.find(row => row.kind === 'changed')?.changedColumns, [2])
  assert.deepEqual(compareInventory('Testing', 'Development', 'All inventory').counts, result.counts)
  assert.deepEqual(compareInventory('Development', 'Testing', 'Low stock').counts, { added:1, removed:2, changed:0, unchanged:1 })
})
test('native dialects and migration text use engine-specific syntax', () => {
  assert.match(querySql('SQL Server', 'All inventory'), /\[dbo\]\.\[inventory\]/)
  assert.match(querySql('PostgreSQL', 'Low stock'), /public.inventory\nWHERE quantity < 10/)
  assert.match(querySql('MySQL', 'All inventory'), /`inventory`/)
  for (const engine of engines) {
    assert.match(migrationScript(engine), /-- \+migrate Up/)
    assert.match(migrationScript(engine), /-- \+migrate Down/)
    assert.match(migrationScript(engine), /DROP COLUMN reorder_point/)
    assert.ok(!schemaDefinition(engine, false).includes('reorder_point'))
    assert.ok(schemaDefinition(engine, true).includes('reorder_point INT NULL'))
  }
  assert.match(migrationScript('SQL Server'), /ADD reorder_point/)
  assert.match(migrationScript('PostgreSQL'), /ADD COLUMN reorder_point/)
  assert.match(migrationScript('MySQL'), /^-- \+migrate Transaction External\n/)
})
test('rollout requires check and approval and applies in environment order', () => {
  for (const engine of engines) {
    let state = initialRollout()
    assert.equal(rolloutTransition(state, 'advance', engine), state)
    assert.equal(rolloutTransition(state, 'approve', engine), state)
    state = rolloutTransition(state, 'check', engine)
    assert.equal(rolloutTransition(state, 'advance', engine), state)
    state = rolloutTransition(state, 'request', engine)
    assert.equal(rolloutTransition(state, 'advance', engine), state)
    state = rolloutTransition(state, 'approve', engine)
    for (const environment of environments) {
      state = rolloutTransition(state, 'advance', engine)
      assert.equal(state.applied.at(-1), environment)
    }
    assert.deepEqual(state.applied, environments)
    assert.equal(state.phase, 'completed')
    assert.equal(rolloutTransition(state, 'advance', engine), state)
    assert.deepEqual(initialRollout().applied, [])
  }
})
