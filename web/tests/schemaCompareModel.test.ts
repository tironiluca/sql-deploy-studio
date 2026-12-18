import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { SchemaObject } from '../src/api'
import { actionFor, duplicateNames, filterObjects, groupObjects, movedColumns, renameCandidates, summarizeSelection, validateConstraintName } from '../src/components/schemaCompare/model'

const object = (name: string, status: SchemaObject['status'], extra: Partial<SchemaObject> = {}): SchemaObject =>
  ({ key:`Table|dbo|${name}`, schema:'dbo', name, type:'Table', status, canGenerateUpdate:status === 'Different' || status === 'SourceOnly', ...extra })
const all = { Identical:true, Different:true, SourceOnly:true, DestinationOnly:true }

test('actions follow the Visual Studio vocabulary and honour drops and ticks', () => {
  assert.equal(actionFor(object('A', 'SourceOnly'), true, false), 'Add')
  assert.equal(actionFor(object('A', 'Different'), true, false), 'Change')
  assert.equal(actionFor(object('A', 'Different'), false, false), 'Skip')
  assert.equal(actionFor(object('A', 'DestinationOnly'), true, false), 'Skip')
  assert.equal(actionFor(object('A', 'DestinationOnly'), true, true), 'Delete')
  assert.equal(actionFor(object('A', 'Identical'), true, false), 'None')
  assert.equal(actionFor(object('A', 'Identical', { renameMismatches:[{ kind:'PRIMARY KEY', sourceName:'a', destinationName:'b', suggestedName:'c' }] }), true, false), 'Adjust')
})

test('filters by status and by name or type', () => {
  const items = [object('Orders', 'Different'), object('Users', 'Identical'), object('Audit', 'SourceOnly')]
  assert.deepEqual(filterObjects(items, { ...all, Identical:false }, '').map(item => item.name), ['Orders', 'Audit'])
  assert.deepEqual(filterObjects(items, all, ' user ').map(item => item.name), ['Users'])
  assert.equal(filterObjects(items, all, 'dbo.orders').length, 1)
})

test('groups by type in canonical order, by action, by schema or not at all', () => {
  const items = [object('B', 'Different'), { ...object('V1', 'SourceOnly'), type:'View', key:'View|dbo|V1' }, { ...object('S1', 'Different'), type:'Schema', key:'Schema|dbo|S1' }, object('A', 'SourceOnly', { schema:'sales', key:'Table|sales|A' })]
  const none = new Set<string>()
  assert.deepEqual(groupObjects(items, 'type', none, false).map(group => [group.id, group.label, group.objects.length]), [['Schema', 'Schemas', 1], ['Table', 'Tables', 2], ['View', 'Views', 1]])
  assert.deepEqual(groupObjects(items, 'action', new Set(items.map(item => item.key)), false).map(group => group.label), ['Add', 'Change'])
  assert.deepEqual(groupObjects(items, 'action', none, false).map(group => group.label), ['Skip'])
  assert.deepEqual(groupObjects(items, 'schema', none, false).map(group => group.id), ['dbo', 'sales'])
  assert.deepEqual(groupObjects(items, 'none', none, false).map(group => group.objects.length), [4])
  assert.deepEqual(groupObjects([], 'none', none, false), [])
})

test('summarises the selection by action and ignores unscriptable objects', () => {
  const items = [object('A', 'SourceOnly'), object('B', 'Different'), object('C', 'DestinationOnly'), object('D', 'Identical')]
  const keys = items.map(item => item.key)
  assert.deepEqual(summarizeSelection(items, keys, false), { Add:1, Change:1, Delete:0, Adjust:0, Skip:0, None:0 })
  assert.equal(summarizeSelection(items, keys, true).Delete, 1)
})

test('rename candidates prefer the full list and fall back to the unignored pairs', () => {
  const pair = (name: string) => ({ kind:'PRIMARY KEY', sourceName:name, destinationName:`${name}2`, suggestedName:name })
  assert.deepEqual(renameCandidates(object('A', 'Different', { renameMismatches:[pair('x')], nameMismatches:[pair('y')] })), [pair('x')])
  assert.deepEqual(renameCandidates(object('A', 'Different', { nameMismatches:[pair('y')] })), [pair('y')])
  assert.deepEqual(renameCandidates(object('A', 'Different')), [])
})

test('validates proposed constraint names', () => {
  assert.equal(validateConstraintName('PK_Orders'), '')
  assert.match(validateConstraintName('   '), /Enter a name/)
  assert.match(validateConstraintName('x'.repeat(129)), /128/)
  assert.match(validateConstraintName('a\nb'), /control/)
  assert.deepEqual([...duplicateNames(['PK_A', 'pk_a ', 'PK_B'])], ['pk_a'])
})

test('finds columns whose position differs', () => {
  assert.deepEqual([...movedColumns(['Id', 'Code', 'Name'], ['Code', 'Id', 'Name'])].sort(), ['code', 'id'])
  assert.equal(movedColumns(['Id'], ['Id']).size, 0)
})
