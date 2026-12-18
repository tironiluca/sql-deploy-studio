import test from 'node:test'
import assert from 'node:assert/strict'
import { compareQueryResults, comparisonColumns } from '../src/sql/queryComparison'

const result = (rows:unknown[][], columns = ['Id', 'Name']) => ({ columns, rows })
const idKey = comparisonColumns(['Id', 'Name'], ['Id', 'Name'])[0].id

test('entire-row comparison ignores ordering and preserves duplicate counts', () => {
  const diff = compareQueryResults(result([[1, 'a'], [1, 'a'], [2, 'b']]), result([[2, 'b'], [1, 'a'], [3, 'c']]))
  assert.deepEqual(diff.counts, { added:1, removed:1, changed:0, unchanged:2 })
  assert.equal(diff.rows[1].kind, 'removed')
})

test('key matching pairs changed rows and identifies changed cells', () => {
  const diff = compareQueryResults(result([[1, 'old'], [2, 'same'], [4, 'gone']]), result([[2, 'same'], [1, 'new'], [3, 'added']]), [idKey])
  assert.deepEqual(diff.counts, { added:1, removed:1, changed:1, unchanged:1 })
  assert.deepEqual(diff.rows[0].changedColumns, [1])
  assert.equal(diff.rows[0].rightIndex, 1)
})

test('composite keys disambiguate duplicates and preserve typed and null key values', () => {
  const columns = ['Id', 'Region', 'Value']
  const keys = comparisonColumns(columns, columns).slice(0, 2).map(column => column.id)
  const left = result([[1, null, 'a'], [1, '', 'b'], ['1', null, 'c']], columns)
  const right = result([['1', null, 'changed'], [1, '', 'b'], [1, null, 'a']], columns)
  assert.equal(compareQueryResults(left, right, keys).counts.changed, 1)
  assert.match(compareQueryResults(left, right, [keys[0]]).error!, /Baseline contains duplicate/)
  assert.match(compareQueryResults(result([[1, 'a']]), result([[1, 'a'], [1, 'b']]), [idKey]).error!, /Compared connection contains duplicate/)
})

test('value equality distinguishes types, case, whitespace, NULL and empty strings', () => {
  for (const [a, b] of [[null, ''], [1, '1'], [false, 0], ['a', 'A'], ['a', 'a ']]) {
    assert.equal(compareQueryResults(result([[1, a]]), result([[1, b]]), [idKey]).counts.changed, 1)
  }
  assert.equal(compareQueryResults(result([[1, { a:1, b:[true, null] }]]), result([[1, { b:[true, null], a:1 }]]), [idKey]).counts.unchanged, 1)
})

test('columns align by name and occurrence, including duplicates and changed schemas', () => {
  const left = result([[1, 'first', 'second']], ['Id', 'Name', 'Name'])
  const reordered = result([['first', 'second', 1]], ['Name', 'Name', 'Id'])
  assert.equal(compareQueryResults(left, reordered).counts.unchanged, 1)
  const diff = compareQueryResults(left, result([[1, 'first', null]], ['Id', 'Name', 'Extra']), [idKey])
  assert.equal(diff.schemaChanged, true)
  assert.deepEqual(diff.rows[0].changedColumns, [2, 3])
  assert.equal(diff.columns.length, 4)
  assert.match(compareQueryResults(left, result([[1]], ['Id']), [diff.columns[1].id]).error!, /key column is missing/)
})

test('empty results still report schema differences and do not invent rows', () => {
  assert.deepEqual(compareQueryResults(result([]), result([])).counts, { added:0, removed:0, changed:0, unchanged:0 })
  assert.equal(compareQueryResults(result([], ['Id']), result([], ['Other'])).schemaChanged, true)
})
