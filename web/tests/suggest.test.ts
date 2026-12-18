import { test } from 'node:test'
import assert from 'node:assert/strict'
import { activeToken, columnSuggestions, filterSuggestions, findTable, pickSuggestion, schemaSuggestions, tableSuggestions } from '../src/sql/suggest'

const tables = [{ schema:'dbo', name:'Lookup', columnCount:3 }, { schema:'dbo', name:'LookupType', columnCount:2 }, { schema:'sales', name:'Region', columnCount:4 }]
const column = (name:string, extra:object = {}) => ({ ordinal:1, name, type:'int', isNullable:false, ...extra })
const values = (items:{ value:string }[]) => items.map(item => item.value)

test('prefix matches rank before substring matches and are case-insensitive', () => {
  const items = ['ParentId', 'Id', 'Valid'].map(value => ({ value }))
  assert.deepEqual(values(filterSuggestions(items, 'id')), ['Id', 'ParentId', 'Valid'])
})
test('an identical lone suggestion is hidden but a differently cased one is offered', () => {
  assert.deepEqual(filterSuggestions([{ value:'Lookup' }], 'Lookup'), [])
  assert.deepEqual(values(filterSuggestions([{ value:'Lookup' }], 'lookup')), ['Lookup'])
})
test('words already chosen in a list are not offered again', () => {
  assert.deepEqual(values(filterSuggestions([{ value:'Id' }, { value:'Code' }], '', ['id'])), ['Code'])
})
test('the word after the last comma is completed and earlier words are kept', () => {
  assert.deepEqual(activeToken('Id, Co', true), { head:'Id,', token:' Co' })
  assert.equal(pickSuggestion('Id, Co', 'Code', true), 'Id, Code, ')
  assert.equal(pickSuggestion('Co', 'Code', true), 'Code, ')
  assert.equal(pickSuggestion('Lo', 'Lookup', false), 'Lookup')
})
test('tables are scoped to a known schema and carry their schema otherwise', () => {
  assert.deepEqual(values(tableSuggestions(tables, 'DBO')), ['Lookup', 'LookupType'])
  const all = tableSuggestions(tables, '')
  assert.deepEqual(all.map(item => [item.value, item.meta]), [['Lookup', 'dbo'], ['LookupType', 'dbo'], ['Region', 'sales']])
  assert.deepEqual(schemaSuggestions(tables).map(item => [item.value, item.detail]), [['dbo', '2 tables'], ['sales', '1 table']])
})
test('a typed table resolves to the catalog spelling only on an exact match', () => {
  assert.deepEqual(findTable(tables, ' DBO ', 'lookup'), tables[0])
  assert.equal(findTable(tables, 'dbo', 'Look'), undefined)
})
test('columns the server cannot compare are never suggested and keys and ignored columns stay disjoint', () => {
  const columns = [column('Id', { isIdentity:true }), column('Code', { type:'nvarchar(20)', isNullable:true }), column('Total', { isComputed:true }),
    column('Version', { type:'timestamp' }), column('Valid', { isGeneratedAlways:true }), column('Note', { type:'nvarchar(max)' })]
  assert.deepEqual(columnSuggestions(columns, ''), [{ value:'Id', detail:'int · identity' }, { value:'Code', detail:'nvarchar(20) · nullable' }, { value:'Note', detail:'nvarchar(max)' }])
  assert.deepEqual(values(columnSuggestions(columns, 'id, note')), ['Code'])
})
