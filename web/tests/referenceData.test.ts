import {test} from 'node:test'
import assert from 'node:assert/strict'
import {referenceQueryScript} from '../src/sql/referenceData'

test('Query receives edited forward SQL in a transaction without rollback SQL',()=>{
  const script=referenceQueryScript('-- +migrate Transaction Atomic\n-- +migrate Up\nUPDATE dbo.Lookup SET Value=2;\n-- +migrate Down\nDELETE dbo.Lookup;')
  assert.match(script,/BEGIN TRANSACTION;/);assert.match(script,/COMMIT TRANSACTION;/);assert.match(script,/ROLLBACK TRANSACTION;/)
  assert.match(script,/UPDATE dbo.Lookup SET Value=2;/);assert.doesNotMatch(script,/DELETE dbo.Lookup|\+migrate/)
})
test('incomplete or ambiguous migration sections cannot be opened in Query',()=>{
  for(const content of ['SELECT 1;','-- +migrate Up\n-- +migrate Down','-- +migrate Down\nSELECT 1;\n-- +migrate Up','-- +migrate Up\nSELECT 1;\n-- +migrate Up\n-- +migrate Down'])assert.throws(()=>referenceQueryScript(content))
})
test('native reference queries commit only the reviewed forward changes',()=>{
  const text='-- +migrate Transaction Atomic\n-- +migrate Up\nUPDATE labels SET value=1;\n-- +migrate Down\nDELETE FROM labels;'
  assert.equal(referenceQueryScript(text,'postgresql'),'BEGIN;\nUPDATE labels SET value=1;\nCOMMIT;\n')
  assert.equal(referenceQueryScript(text,'mysql'),'SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;\nSTART TRANSACTION;\nUPDATE labels SET value=1;\nCOMMIT;\n')
})
