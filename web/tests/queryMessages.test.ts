import test from 'node:test'
import assert from 'node:assert/strict'
import { additionalQueryMessages } from '../src/sql/queryMessages'
import type { QueryBatchOutcome, QueryResult } from '../src/api'

const batch = (messages?:string[]):QueryBatchOutcome => ({ batchNumber:1, startLine:1, endLine:1, succeeded:true, elapsedMilliseconds:1, messages })
const result = (messages:string[]):QueryResult => ({ columns:[], rows:[], rowCount:0, truncated:false, messages })

test('batch messages appear once while cleanup and capture-limit notices remain visible', () => {
  assert.deepEqual(additionalQueryMessages(result(['Done', 'Done', 'Rolled back', 'Output truncated']), [batch(['Done']), batch(['Done'])]), ['Rolled back', 'Output truncated'])
})

test('a repeated message outside the batch remains visible', () => {
  assert.deepEqual(additionalQueryMessages(result(['Notice', 'Notice', 'Notice']), [batch(['Notice']), batch(['Notice'])]), ['Notice'])
})

test('older responses without per-batch messages retain all connection output', () => {
  assert.deepEqual(additionalQueryMessages(result(['Notice', 'Notice']), [batch()]), ['Notice', 'Notice'])
  assert.deepEqual(additionalQueryMessages(undefined, []), [])
})
