import { test } from 'node:test'
import assert from 'node:assert/strict'
import { completionContext } from '../src/sql/completion'
import { buildInsertScript, sqlLiteral } from '../src/sql/insertScript'

const users = { schema:'dbo', name:'Users', type:'table' as const }
const tableColumns = [
  { ordinal:1, name:'UserId', type:'int', isNullable:false, isIdentity:true },
  { ordinal:2, name:'DisplayName', type:'nvarchar(100)', isNullable:true },
  { ordinal:3, name:'Active', type:'bit', isNullable:false },
  { ordinal:4, name:'Created', type:'datetime2(7)', isNullable:false },
  { ordinal:5, name:'Balance', type:'decimal(10,2)', isNullable:true },
  { ordinal:6, name:'Avatar', type:'varbinary(max)', isNullable:true },
  { ordinal:7, name:'FullName', type:'nvarchar(200)', isNullable:true, isComputed:true },
  { ordinal:8, name:'RowVer', type:'timestamp', isNullable:false },
]
const build = (resultColumns:string[], rows:unknown[][], extra = {}) => buildInsertScript({ object:users, targetName:'Dev', resultColumns, rows, tableColumns, ...extra })

test('identity, computed and rowversion columns are left to the database', () => {
  const result = build(['UserId', 'DisplayName', 'FullName', 'RowVer'], [[7, 'Ada', 'Ada L', 'AAAAAAAAB9E=']])
  assert.deepEqual(result.columns, ['DisplayName'])
  assert.deepEqual(result.skipped.map(s => s.name), ['UserId', 'FullName', 'RowVer'])
  assert.match(result.script, /^INSERT INTO \[dbo\]\.\[Users\] \(\[DisplayName\]\) VALUES \(N'Ada'\);$/m)
  assert.doesNotMatch(result.script, /^INSERT.*UserId/m)
})
test('literals follow the column type', () => {
  assert.equal(sqlLiteral(null, 'int'), 'NULL')
  assert.equal(sqlLiteral("O'Brien", 'varchar(20)'), "N'O''Brien'")
  assert.equal(sqlLiteral(true, 'bit'), '1')
  assert.equal(sqlLiteral(-12.5, 'decimal(10,2)'), '-12.5')
  assert.equal(sqlLiteral('2024-05-01T10:20:30.1234567', 'datetime2(7)'), "'2024-05-01T10:20:30.1234567'")
  assert.equal(sqlLiteral('2024-05-01T00:00:00', 'date'), "'2024-05-01'")
  assert.equal(sqlLiteral('5F2A1C9E-0000-0000-0000-000000000001', 'uniqueidentifier'), "'5F2A1C9E-0000-0000-0000-000000000001'")
  assert.equal(sqlLiteral('AQID/w==', 'varbinary(max)'), '0x010203ff')
  assert.equal(sqlLiteral('', 'varbinary(8)'), '0x')
  assert.equal(sqlLiteral('1,2', 'int'), "N'1,2'")
})
test('statements are written per row in result order with escaped identifiers', () => {
  const odd = { schema:'my]schema', name:'T', type:'table' as const }
  const result = buildInsertScript({ object:odd, targetName:'Dev', resultColumns:['Active', 'DisplayName'], rows:[[true, 'a\nb'], [false, null]], tableColumns })
  assert.match(result.script, /^INSERT INTO \[my\]\]schema\]\.\[T\] \(\[Active\], \[DisplayName\]\) VALUES \(1, N'a\nb'\);$/m)
  assert.match(result.script, /^INSERT INTO .* VALUES \(0, NULL\);$/m)
  assert.equal(result.rowCount, 2)
})
test('result columns match case-insensitively; unknown and duplicate columns are reported', () => {
  const result = build(['displayname', 'DisplayName', 'Upper'], [['x', 'y', 'z']])
  assert.deepEqual(result.columns, ['DisplayName'])
  assert.deepEqual(result.skipped, [{ name:'DisplayName', reason:'duplicate column name' }, { name:'Upper', reason:'not a column of dbo.Users' }])
  assert.match(result.script, /VALUES \(N'x'\);/)
})
test('nothing is scripted when no returned column can be inserted', () => {
  assert.equal(build(['UserId'], [[1]]).script, '')
  assert.equal(build(['Nope'], [[1]]).script, '')
})
test('the header reports the omitted columns and a truncated result', () => {
  const { script } = build(['UserId', 'DisplayName'], [[1, 'a']], { truncated:true })
  assert.match(script, /^-- 1 row from Dev as INSERT statements for \[dbo\]\.\[Users\]\.$/m)
  assert.match(script, /^-- Left out: \[UserId\] \(identity, the database generates it\)\.$/m)
  assert.match(script, /^-- Result limit reached/m)
})
test('the source table is detected from a single-table FROM clause', () => {
  const objects = [users, { schema:'sales', name:'Orders', type:'table' as const }]
  const found = (sql:string) => completionContext(sql, 0, objects).bindings.map(b => b.object.name)
  assert.deepEqual(found('SELECT * FROM dbo.Users WHERE UserId > 3'), ['Users'])
  assert.deepEqual(found('select top 5 * from [dbo].[users] u; SELECT * FROM sales.Orders'), ['Users'])
  assert.deepEqual(found('SELECT * FROM dbo.Users u JOIN sales.Orders o ON o.UserId = u.UserId'), ['Users', 'Orders'])
  assert.deepEqual(found('SELECT * FROM (SELECT 1 AS x) d'), [])
})

test('native INSERTs retain writable timestamps and escape text and binary per dialect', () => {
  const pg = build(['DisplayName', 'Active', 'RowVer'], [["O'Brien", true, '2026-01-02']], { object:{ ...users, engine:'postgresql' } })
  assert.match(pg.script, /INSERT INTO "dbo"\."Users" \("DisplayName", "Active", "RowVer"\) VALUES \('O''Brien', TRUE, '2026-01-02'\);/)
  const mysql = build(['DisplayName', 'Avatar'], [['a\\b', 'AQID/w==']], { object:{ ...users, engine:'mysql' } })
  assert.match(mysql.script, /INSERT INTO `dbo`\.`Users` \(`DisplayName`, `Avatar`\) VALUES \(CONVERT\(X'615c62' USING utf8mb4\), X'010203ff'\);/)
  assert.equal(sqlLiteral('AQID/w==', 'bytea', 'postgresql'), "decode('010203ff', 'hex')")
  assert.equal(sqlLiteral("a\\'b", 'text', 'postgresql'), "E'a\\\\''b'")
})

test('native result exports do not silently map case-mismatched names', () => {
  for (const engine of ['postgresql', 'mysql'] as const) {
    const result = build(['displayname'], [['not DisplayName']], { object:{ ...users, engine } })
    assert.equal(result.script, '')
    assert.match(result.skipped[0].reason, /not a column/)
  }
})
