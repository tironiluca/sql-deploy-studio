import { test } from 'node:test'
import assert from 'node:assert/strict'
import { compareQueryResults, comparisonColumns } from '../src/sql/queryComparison'
import { buildUpdateScript } from '../src/sql/updateScript'

const labels = { object:{ schema:'dbo', name:'Labels', type:'table' as const }, baselineName:'QA', comparedName:'DEV' }
const tableColumns = [
  { ordinal:1, name:'Id', type:'int', isNullable:false, isIdentity:true },
  { ordinal:2, name:'Name', type:'nvarchar(50)', isNullable:true },
  { ordinal:3, name:'Active', type:'bit', isNullable:false },
  { ordinal:4, name:'Region', type:'varchar(10)', isNullable:true },
  { ordinal:5, name:'Upper', type:'nvarchar(50)', isNullable:true, isComputed:true },
]
const all = { insert:true, update:true, delete:true }
const result = (rows:unknown[][], columns = ['Id', 'Name', 'Active']) => ({ columns, rows })
const idKey = (columns = ['Id', 'Name', 'Active']) => comparisonColumns(columns, columns)[0].id
function build(left:unknown[][], right:unknown[][], extra:Partial<Parameters<typeof buildUpdateScript>[0]> = {}, columns = ['Id', 'Name', 'Active']) {
  const keyColumns = extra.keyColumns ?? [idKey(columns)]
  const diff = compareQueryResults(result(left, columns), result(right, columns), keyColumns)
  return buildUpdateScript({ ...labels, diff, rows:diff.rows, keyColumns, tableColumns, include:all, ...extra })
}

test('removed rows are deleted, changed rows updated and added rows inserted, in one transaction', () => {
  const { script, counts } = build([[1, 'old', true], [2, 'same', true], [3, 'gone', false]], [[1, 'new', true], [2, 'same', true], [4, 'added', false]])
  assert.deepEqual(counts, { insert:1, update:1, delete:1 })
  assert.match(script, /^-- Update script for \[dbo\]\.\[Labels\] on QA \(baseline\): makes it match DEV \(compared\)\.$/m)
  assert.match(script, /^-- 1 DELETE, 1 UPDATE and 1 INSERT statements, rows paired by \[Id\]\./m)
  assert.match(script, /^DELETE FROM \[dbo\]\.\[Labels\] WHERE \[Id\] = 3;$/m)
  assert.match(script, /^UPDATE \[dbo\]\.\[Labels\] SET \[Name\] = N'new' WHERE \[Id\] = 1;$/m)
  assert.match(script, /^INSERT INTO \[dbo\]\.\[Labels\] \(\[Id\], \[Name\], \[Active\]\) VALUES \(4, N'added', 0\);$/m)
  assert.ok(script.indexOf('DELETE FROM') < script.indexOf('UPDATE [') && script.indexOf('UPDATE [') < script.indexOf('INSERT INTO'))
  assert.match(script, /SET XACT_ABORT ON;\nBEGIN TRANSACTION;[\s\S]*COMMIT TRANSACTION;\n$/)
  assert.doesNotMatch(script, /\[Id\] = 2/)
})
test('an identity key keeps its value on INSERT, which is bracketed by IDENTITY_INSERT', () => {
  const { script } = build([], [[7, 'x', true]])
  assert.match(script, /-- Insert rows only in the compared connection \(1\)\nSET IDENTITY_INSERT \[dbo\]\.\[Labels\] ON;\nINSERT INTO [^\n]*VALUES \(7, N'x', 1\);\nSET IDENTITY_INSERT \[dbo\]\.\[Labels\] OFF;/)
  const noIdentity = build([], [['a', true]], { keyColumns:[idKey(['Name', 'Active'])] }, ['Name', 'Active'])
  assert.doesNotMatch(noIdentity.script, /IDENTITY_INSERT/)
})
test('only the changed columns are updated, with every key column in the WHERE and NULL keys tested with IS NULL', () => {
  const columns = ['Id', 'Region', 'Name', 'Active']
  const keys = comparisonColumns(columns, columns).slice(0, 2).map(column => column.id)
  const { script } = build([[1, null, 'a', true], [2, 'EU', 'b', true]], [[1, null, 'a2', false], [2, 'EU', 'b', true]], { keyColumns:keys }, columns)
  assert.match(script, /^UPDATE \[dbo\]\.\[Labels\] SET \[Name\] = N'a2', \[Active\] = 0 WHERE \[Id\] = 1 AND \[Region\] IS NULL;$/m)
  assert.doesNotMatch(script, /\[Id\] = 2/)
})
test('values are escaped and typed from the table column', () => {
  const { script } = build([[1, 'x', true]], [[1, "O'Brien\nnext", false]])
  assert.match(script, /SET \[Name\] = N'O''Brien\nnext', \[Active\] = 0 WHERE/)
})
test('statement kinds can be left out and an empty result produces no script', () => {
  const left = [[1, 'old', true], [3, 'gone', false]], right = [[1, 'new', true], [4, 'added', false]]
  const noDelete = build(left, right, { include:{ ...all, delete:false } })
  assert.deepEqual(noDelete.counts, { insert:1, update:1, delete:0 })
  assert.doesNotMatch(noDelete.script, /DELETE FROM/)
  const none = build(left, right, { include:{ insert:false, update:false, delete:false } })
  assert.equal(none.script, '')
  assert.equal(build([[1, 'same', true]], [[1, 'same', true]]).script, '')
})
test('generated, unknown and duplicate columns are reported and never written', () => {
  const columns = ['Id', 'Name', 'Upper', 'Missing', 'Name']
  const { script, skipped, counts } = build([[1, 'a', 'A', 1, 'dup']], [[1, 'b', 'B', 2, 'dup2']], {}, columns)
  assert.equal(counts.update, 1)
  assert.match(script, /^UPDATE \[dbo\]\.\[Labels\] SET \[Name\] = N'b' WHERE \[Id\] = 1;$/m)
  assert.deepEqual(skipped, [{ name:'Upper', reason:'computed column' }, { name:'Missing', reason:'not a column of dbo.Labels' }, { name:'Name', reason:'duplicate column name' }])
  assert.match(script, /^-- Left out: \[Upper\] \(computed column\), \[Missing\] \(not a column of dbo\.Labels\), \[Name\] \(duplicate column name\)\.$/m)
})
test('a change confined to columns that cannot be updated is reported instead of scripted', () => {
  const columns = ['Name', 'Id', 'Active']
  const keyColumns = [comparisonColumns(columns, columns)[0].id]
  const { script, counts, unscripted } = build([['a', 1, true], ['b', 2, true]], [['a', 9, true], ['b', 2, false]], { keyColumns }, columns)
  assert.deepEqual(counts, { insert:0, update:1, delete:0 })
  assert.equal(unscripted, 1)
  assert.match(script, /^-- 1 changed row differs only in columns that cannot be updated, so it is not scripted\.$/m)
  assert.match(script, /^-- Left out: \[Id\] \(identity, inserted with its value but never updated\)\.$/m)
})
test('columns absent on one side are not compared, and columns missing from the table block the key', () => {
  const diff = compareQueryResults(result([[1, 'a']], ['Id', 'Name']), result([[1, 'b', true]], ['Id', 'Name', 'Active']), [idKey()])
  const { script } = buildUpdateScript({ ...labels, diff, rows:diff.rows, keyColumns:[idKey()], tableColumns, include:all })
  assert.match(script, /SET \[Name\] = N'b' WHERE \[Id\] = 1;/)
  assert.doesNotMatch(script, /Active/)
  const outsider = buildUpdateScript({ ...labels, diff, rows:diff.rows, keyColumns:[idKey()], tableColumns:tableColumns.slice(1), include:all })
  assert.equal(outsider.script, '')
  assert.match(outsider.error!, /^Key column Id cannot be used: not a column of dbo\.Labels\.$/)
})
test('keys are required', () => {
  const diff = compareQueryResults(result([[1, 'a', true]]), result([[2, 'a', true]]))
  const built = buildUpdateScript({ ...labels, diff, rows:diff.rows, keyColumns:[], tableColumns, include:all })
  assert.equal(built.script, '')
  assert.match(built.error!, /Choose key columns/)
})

test('native comparison scripts use baseline dialect for identity inserts, changes and transactions', () => {
  for (const engine of ['postgresql', 'mysql'] as const) {
    const { script } = build([[1, 'old', true], [2, 'gone', true]], [[1, 'new', false], [3, 'new', true]], { object:{ ...labels.object, engine } })
    assert.match(script, /START TRANSACTION;[\s\S]*COMMIT;\n$/)
    assert.doesNotMatch(script, /XACT_ABORT|IDENTITY_INSERT/)
    if (engine === 'postgresql') {
      assert.match(script, /UPDATE "dbo"\."Labels" SET "Name" = 'new', "Active" = FALSE WHERE "Id" = 1;/)
      assert.match(script, /OVERRIDING SYSTEM VALUE VALUES \(3, 'new', TRUE\);/)
    } else {
      assert.match(script, /DELETE FROM `dbo`\.`Labels` WHERE `Id` = 2;/)
      assert.match(script, /INSERT INTO `dbo`\.`Labels` \(`Id`, `Name`, `Active`\) VALUES \(3, 'new', 1\);/)
    }
  }
})

test('native comparison scripts require exact column names for the row key', () => {
  const cols = ['id', 'Name', 'Active']
  const result = build([[1, 'old', true]], [[1, 'new', false]], { object:{ ...labels.object, engine:'postgresql' }, keyColumns:[comparisonColumns(cols, cols)[0].id] }, cols)
  assert.equal(result.script, '')
  assert.match(result.error!, /Key column id cannot be used/)
})
