import { test } from 'node:test'
import assert from 'node:assert/strict'
import { columnBindings, completionContext, objectKey, quoteIdentifier, sqlSuggestions } from '../src/sql/completion'
import { compareCells, delimitedText } from '../src/sql/results'

const users = { schema:'dbo', name:'Users', type:'table' as const }
const orders = { schema:'sales', name:'Order Details', type:'view' as const }
const objects = [users, orders]
const columns = new Map([[objectKey(users), [{ ordinal:1, name:'UserId', type:'int', isNullable:false }]], [objectKey(orders), [{ ordinal:1, name:'Order]Id', type:'int', isNullable:true }]]])
function context(sql:string) {
  const offset = sql.indexOf('|')
  return completionContext(sql.replace('|', ''), offset, objects)
}
function suggest(sql:string) { return sqlSuggestions(context(sql), objects, columns) }

test('schema completion inserts only the object after the dot', () => {
  assert.deepEqual(suggest('SELECT * FROM sales.|').filter(s => s.kind === 'view').map(s => s.insertText), ['[Order Details]'])
})
test('aliases resolve columns even when the FROM clause follows the cursor', () => {
  assert.equal(suggest('SELECT u.| FROM dbo.Users AS u')[0].insertText, '[UserId]')
  assert.equal(suggest('SELECT [o].| FROM [sales].[Order Details] [o]')[0].insertText, '[Order]]Id]')
})
test('unique column names stay unqualified in a join', () => {
  const items = suggest('SELECT | FROM dbo.Users u JOIN [sales].[Order Details] o ON 1=1').filter(s => s.kind === 'column')
  assert.deepEqual(items.map(s => s.insertText), ['[UserId]', '[Order]]Id]'])
})
test('ambiguous column names use the shortest available qualifier', () => {
  const ctx = context('SELECT User| FROM dbo.Users AS u JOIN [sales].[Order Details] ON 1=1')
  const duplicateColumns = new Map(columns)
  duplicateColumns.set(objectKey(orders), columns.get(objectKey(users))!)
  const suggestions = sqlSuggestions(ctx, objects, duplicateColumns).filter(item=>item.kind==='column')
  assert.deepEqual(suggestions.map(item=>item.insertText), ['[u].[UserId]', '[Order Details].[UserId]'])
})
test('quoted identifier replacement includes the opening bracket and suffix', () => {
  const sql = 'SELECT * FROM dbo.Users u WHERE u.[Us|erId] = 1'
  const ctx = context(sql)
  const text = sql.replace('|', '')
  assert.equal(text.slice(ctx.start, ctx.end), '[UserId]')
  assert.equal(sqlSuggestions(ctx, objects, columns)[0].insertText, '[UserId]')
  assert.equal(quoteIdentifier('odd]name'), '[odd]]name]')
})
test('comments and escaped strings suppress suggestions', () => {
  for (const sql of ["SELECT 'it''s u.|'", 'SELECT 1 -- u.|', '/* outer /* inner */ u.| */']) assert.deepEqual(suggest(sql), [])
  assert.equal(suggest("SELECT u.| FROM dbo.Users u -- JOIN sales.Fake f")[0].label, 'UserId')
})
test('aliases do not leak across semicolon and GO statement boundaries', () => {
  assert.deepEqual(columnBindings(context('SELECT * FROM dbo.Users u; SELECT u.|')), [])
  assert.deepEqual(columnBindings(context('SELECT * FROM dbo.Users u\nGO\nSELECT u.|')), [])
})
test('cross-database objects and ambiguous unqualified names do not borrow metadata', () => {
  assert.deepEqual(columnBindings(context('SELECT u.| FROM OtherDb.dbo.Users u')), [])
  const sql = 'SELECT u. FROM Users u'
  assert.equal(completionContext(sql, 9, [users, { ...users, schema:'other' }]).bindings.length, 0)
})
test('keywords and snippets work without database metadata', () => {
  const ctx = completionContext('SEL', 3, [])
  assert.ok(sqlSuggestions(ctx, [], new Map()).some(s => s.label === 'SELECT'))
})
test('function parentheses retain the surrounding query scope', () => {
  assert.equal(suggest('SELECT COUNT(u.|) FROM dbo.Users u')[0].label, 'UserId')
})
test('sibling and outer subquery aliases do not leak into a local scope', () => {
  const items = suggest('SELECT (SELECT u.UserId FROM dbo.Users u), (SELECT o.| FROM [sales].[Order Details] o) FROM dbo.Users u')
  assert.deepEqual(items.filter(s => s.kind === 'column').map(s => s.label), ['Order]Id'])
})
test('sorting keeps numbers numeric and puts nulls first', () => {
  assert.deepEqual([10, 2, null, -3].sort(compareCells), [null, -3, 2, 10])
  assert.ok(compareCells('item2', 'item10') < 0)
})
test('CSV preserves delimiters, quotes, Unicode, newlines, booleans and nulls', () => {
  assert.equal(delimitedText([['a,b', 'a"b', 'c\nd', 'città', null, false, -10]], ','), '"a,b","a""b","c\nd","città","","false","-10"')
})
test('spreadsheet export neutralizes formula text without changing numeric values', () => {
  assert.equal(delimitedText([['=1+1', '+cmd', '-10', '@SUM(A1)', -10]], '\t'), "'=1+1\t'+cmd\t'-10\t'@SUM(A1)\t-10")
  assert.equal(delimitedText([['x\ty', 'x\ny']], '\t'), '"x\ty"\t"x\ny"')
})
