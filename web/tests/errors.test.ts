import { test } from 'node:test'
import assert from 'node:assert/strict'
import { errorLine, errorMessage } from '../src/errors'

test('errorMessage shows an Error message and falls back for anything else', () => {
  assert.equal(errorMessage(new Error('Boom'), 'Fallback'), 'Boom')
  assert.equal(errorMessage('Boom', 'Fallback'), 'Fallback')
  assert.equal(errorMessage(undefined, 'Fallback'), 'Fallback')
  assert.equal(errorMessage({ message: 'Boom' }, 'Fallback'), 'Fallback')
})

test('errorMessage has a generic default fallback', () => {
  assert.equal(errorMessage(null), 'Something went wrong. Please try again.')
})

test('errorLine keeps only the first line of a multi-line Error message', () => {
  assert.equal(errorLine(new Error('Line 1\nLine 2'), 'Fallback'), 'Line 1')
  assert.equal(errorLine(new Error('Only line'), 'Fallback'), 'Only line')
  assert.equal(errorLine(42, 'Fallback'), 'Fallback')
})
