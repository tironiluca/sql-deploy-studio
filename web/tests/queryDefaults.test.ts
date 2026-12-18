import { test } from 'node:test'
import assert from 'node:assert/strict'
import { DEFAULT_QUERY_DEFAULTS, defaultQueryTarget, normalizeQueryDefaults, withDefaultConnection } from '../src/sql/queryDefaults'
import { normalizeSqlPreferences, DEFAULT_SQL_PREFERENCES } from '../src/sql/preferences'
import { DEFAULT_APP_PREFERENCES, normalizeAppPreferences } from '../src/appPreferences'

test('query defaults keep only well-formed values and ignore anything else', () => {
  assert.deepEqual(normalizeQueryDefaults(undefined), DEFAULT_QUERY_DEFAULTS)
  assert.deepEqual(normalizeQueryDefaults('text'), DEFAULT_QUERY_DEFAULTS)
  assert.deepEqual(normalizeQueryDefaults({ wordWrap: 'true', keepHistory: 1, defaultConnections: [] }), DEFAULT_QUERY_DEFAULTS)
  assert.deepEqual(normalizeQueryDefaults({ wordWrap: true, keepHistory: true, extra: 'dropped',
    defaultConnections: { 'project:a': 'target-a', 'project:b': 7, 'project:c': '', '': 'target-d', 'project:e': null } }),
  { wordWrap: true, keepHistory: true, defaultConnections: { 'project:a': 'target-a' } })
  const many = Object.fromEntries(Array.from({ length: 150 }, (_, i) => [`project:${i}`, `target-${i}`]))
  assert.equal(Object.keys(normalizeQueryDefaults({ defaultConnections: many }).defaultConnections).length, 100)
})

test('a hostile __proto__ key is stored as data and never changes the object prototype', () => {
  const parsed = JSON.parse('{"defaultConnections":{"__proto__":"target-a","project:a":"target-b"}}')
  const normalized = normalizeQueryDefaults(parsed)
  assert.equal(Object.getPrototypeOf(normalized.defaultConnections), Object.prototype)
  assert.equal(({} as Record<string, unknown>).polluted, undefined)
  assert.equal(normalized.defaultConnections['project:a'], 'target-b')
})

test('the default connection is the preferred one while it exists, otherwise the first', () => {
  const targets = [{ id: 'a' }, { id: 'b' }, { id: 'c' }]
  assert.equal(defaultQueryTarget(targets, 'b')?.id, 'b')
  assert.equal(defaultQueryTarget(targets, 'gone')?.id, 'a')
  assert.equal(defaultQueryTarget(targets, undefined)?.id, 'a')
  assert.equal(defaultQueryTarget([], 'b'), undefined)
})

test('a default connection is stored per workspace and cleared without touching the others', () => {
  const first = withDefaultConnection(DEFAULT_QUERY_DEFAULTS, 'project:a', 'target-a')
  const second = withDefaultConnection(first, 'project:b', 'target-b')
  assert.deepEqual(second.defaultConnections, { 'project:a': 'target-a', 'project:b': 'target-b' })
  assert.deepEqual(withDefaultConnection(second, 'project:a', 'target-c').defaultConnections, { 'project:b': 'target-b', 'project:a': 'target-c' })
  assert.deepEqual(withDefaultConnection(second, 'project:a').defaultConnections, { 'project:b': 'target-b' })
  assert.deepEqual(first.defaultConnections, { 'project:a': 'target-a' })
})

test('older SQL preferences without query defaults load with the defaults', () => {
  const { query, ...older } = DEFAULT_SQL_PREFERENCES
  assert.deepEqual(normalizeSqlPreferences(older).query, DEFAULT_QUERY_DEFAULTS)
  assert.deepEqual(normalizeSqlPreferences({ ...older, query: { wordWrap: true, defaultConnections: { 'user:1': 't' } } }).query,
    { wordWrap: true, keepHistory: false, defaultConnections: { 'user:1': 't' } })
})

test('app preferences fall back to the defaults for missing or malformed values', () => {
  assert.deepEqual(normalizeAppPreferences(null), DEFAULT_APP_PREFERENCES)
  assert.deepEqual(normalizeAppPreferences({ startPage: 4, defaultWorkspace: {} }), DEFAULT_APP_PREFERENCES)
  assert.deepEqual(normalizeAppPreferences({ startPage: '', defaultWorkspace: 'project:a' }), { startPage: 'targets', defaultWorkspace: 'project:a' })
  assert.deepEqual(normalizeAppPreferences({ startPage: 'query', defaultWorkspace: 'x'.repeat(101) }), { startPage: 'query', defaultWorkspace: '' })
})
