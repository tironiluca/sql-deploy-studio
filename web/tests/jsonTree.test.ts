import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createJsonTree, searchJsonTree } from '../src/sql/jsonTree'

test('JSON paths distinguish array indexes and keys containing punctuation or quotes', () => {
  const root = createJsonTree({ records:[{ 'a.b':1, 'a"b':2, '0':3, '':4 }], 'records[0]':null })
  const record = root.children![0].children![0]
  assert.equal(record.path, '$.records[0]')
  assert.deepEqual(record.children!.map(node => node.path), [
    '$.records[0]["0"]', '$.records[0]["a.b"]', '$.records[0]["a\\"b"]', '$.records[0][""]',
  ])
  assert.equal(root.children![1].path, '$["records[0]"]')
  assert.deepEqual([...searchJsonTree(root, 'a"b').matches], ['$.records[0]["a\\"b"]'])
})

test('search finds nested values regardless of case and retains only their ancestors', () => {
  const root = createJsonTree({ records:[{ name:'Ada' }, { name:'Grace' }], unrelated:false })
  const result = searchJsonTree(root, '  ADA  ')
  assert.deepEqual([...result.matches], ['$.records[0].name'])
  assert.deepEqual([...result.visible].sort(), ['$', '$.records', '$.records[0]', '$.records[0].name'])
  assert.equal(searchJsonTree(root, 'not present').visible.size, 0)
})

test('search handles container keys, null, booleans, numbers, empty containers, and primitive roots', () => {
  const root = createJsonTree({ records:[], empty:{}, missing:null, enabled:false, amount:42 })
  assert.deepEqual([...searchJsonTree(root, 'records').matches], ['$.records'])
  assert.deepEqual([...searchJsonTree(root, 'null').matches], ['$.missing'])
  assert.deepEqual([...searchJsonTree(root, 'false').matches], ['$.enabled'])
  assert.deepEqual([...searchJsonTree(root, '42').matches], ['$.amount'])
  assert.equal(searchJsonTree(root, ' ').matches.size, 0)
  for (const value of [null, true, 42, 'hello', [], {}]) assert.equal(createJsonTree(value).value, value)
  assert.deepEqual([...searchJsonTree(createJsonTree('Hello'), 'hello').visible], ['$'])
})

test('deeply nested JSON is indexed and searched without recursive traversal', () => {
  let value:ReturnType<typeof createJsonTree>['value'] = 'needle'
  for (let i = 0; i < 2000; i++) value = { child:value }
  const root = createJsonTree(value)
  const result = searchJsonTree(root, 'needle')
  assert.equal(result.matches.size, 1)
  assert.equal(result.visible.size, 2001)
})
