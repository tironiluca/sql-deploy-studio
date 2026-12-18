import { test } from 'node:test'
import assert from 'node:assert/strict'
import { formatJson, looksLikeJson, minifyJson } from '../src/sql/json'

test('detects JSON-shaped strings and rejects everything else', () => {
  assert.equal(looksLikeJson('{"a":1}'), true)
  assert.equal(looksLikeJson('[1,2,3]'), true)
  assert.equal(looksLikeJson('  {"a":1}  '), true)
  assert.equal(looksLikeJson('not json'), false)
  assert.equal(looksLikeJson('42'), false)
  assert.equal(looksLikeJson('{"a":'), false)
  assert.equal(looksLikeJson(null), false)
  assert.equal(looksLikeJson(42), false)
})
test('formats and minifies valid JSON, and throws on invalid input', () => {
  assert.equal(formatJson('{"a":1,"b":[1,2]}'), '{\n  "a": 1,\n  "b": [\n    1,\n    2\n  ]\n}')
  assert.equal(minifyJson('{\n  "a": 1\n}'), '{"a":1}')
  assert.throws(() => formatJson('not json'))
  assert.throws(() => minifyJson('{"a":'))
})
