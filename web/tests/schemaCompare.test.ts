import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { SchemaCompareOptions } from '../src/api'
import { normalizeSchemaSql, sideBySideDiff, tokenDiff } from '../src/sql/schemaCompare'

const strict:SchemaCompareOptions = {
  ignoreCase:false, ignoreWhitespace:false, ignoreComments:false, ignoreIdentifierDelimiters:false,
  defaultSchema:'dbo', ignoreDefaultSchemaQualifiers:false, ignoreColumnCollation:false,
  ignoreIdentitySeed:false, ignoreIncrement:false, ignoreWithNocheckOnCheckConstraints:false, ignoreWithNocheckOnForeignKeys:false,
}
const metadata = {...strict, ignoreIdentifierDelimiters:true, ignoreColumnCollation:true,
  ignoreWithNocheckOnCheckConstraints:true, ignoreWithNocheckOnForeignKeys:true}

test('CHECK allowed value order keeps source text and highlights actual expression changes', () => {
  const options = {...strict, ignoreCheckConstraintValueOrder:true}
  const source = "CONSTRAINT [CK_Type] CHECK ([Type]='bool' OR [Type]='text')"
  const equivalent = "CONSTRAINT [CK_Type] CHECK ([Type]='text' OR [Type]='bool')"
  const unchanged = tokenDiff(source, equivalent, options)
  assert.ok(unchanged.oldSegments.every(segment => !segment.changed))
  assert.equal(unchanged.oldSegments.map(segment => segment.text).join(''), source)
  assert.equal(unchanged.newSegments.map(segment => segment.text).join(''), equivalent)
  const changed = tokenDiff(source, equivalent.replace("'bool'", "'image'"), options)
  assert.ok(changed.oldSegments.some(segment => segment.changed && segment.text.includes("'bool'")))
  assert.ok(changed.newSegments.some(segment => segment.changed && segment.text.includes("'image'")))
})

test('every metadata ignore rule is optional and preserves keyword case', () => {
  const cases:[keyof SchemaCompareOptions, string, string][] = [
    ['ignoreColumnCollation', '[Name] nvarchar(40) COLLATE [Latin1_General_CI_AS] NULL', '[Name] nvarchar(40) NULL'],
    ['ignoreColumnCollation', "[Bob's Name] nvarchar(40) collate Latin1_General_CI_AS NULL", "[Bob's Name] nvarchar(40) NULL"],
    ['ignoreWithNocheckOnCheckConstraints', 'CONSTRAINT [CK_Qty] check not trusted ([Qty]>(0))', 'CONSTRAINT [CK_Qty] check ([Qty]>(0))'],
    ['ignoreWithNocheckOnForeignKeys', 'CONSTRAINT [FK_User] foreign key not trusted ([UserId]) REFERENCES [dbo].[Users] ([Id])', 'CONSTRAINT [FK_User] foreign key ([UserId]) REFERENCES [dbo].[Users] ([Id])'],
    ['ignoreIdentifierDelimiters', 'SELECT [Id] FROM [dbo].[Orders]', 'SELECT Id FROM dbo.Orders'],
    ['ignoreIdentifierDelimiters', 'SELECT [Na]]me]', 'SELECT "Na]me"'],
    ['ignoreDefaultSchemaQualifiers', 'SELECT [dbo] . [Orders]', 'SELECT [Orders]'],
    ['ignoreIdentitySeed', '[Id] int identity(-5,2) NOT NULL', '[Id] int identity(10,2) NOT NULL'],
    ['ignoreIncrement', '[Id] int IDENTITY(1,-2) NOT NULL', '[Id] int IDENTITY(1,5) NOT NULL'],
  ]
  for (const [rule, left, right] of cases) {
    assert.notEqual(normalizeSchemaSql(left, strict), normalizeSchemaSql(right, strict), rule)
    const options = {...strict, [rule]:true}
    assert.equal(normalizeSchemaSql(left, options), normalizeSchemaSql(right, options), rule)
  }
})

test('ignore rules work together without hiding literal or identifier changes', () => {
  const options = {...metadata, ignoreCase:true, ignoreWhitespace:true, ignoreComments:true,
    ignoreDefaultSchemaQualifiers:true, ignoreIdentitySeed:true, ignoreIncrement:true}
  assert.equal(normalizeSchemaSql('[Text] nvarchar(40) COLLATE [Latin1_General_CI_AS] NULL', options), normalizeSchemaSql('Text nvarchar ( 40 ) null', options))
  assert.equal(normalizeSchemaSql('[Id] int identity ( -5 , 2 ) NOT NULL', options), normalizeSchemaSql('Id int IDENTITY(100,8) not null', options))
  assert.equal(normalizeSchemaSql('CHECK \n NOT \t TRUSTED ( [Qty] > (0) )', options), normalizeSchemaSql('CHECK(Qty>(0))', options))
  assert.equal(normalizeSchemaSql("SELECT/* comment */[Id], 'keep  spaces'", options), normalizeSchemaSql("select Id, 'keep  spaces'", options))
  assert.equal(normalizeSchemaSql("SELECT n'Keep CASE'", options), normalizeSchemaSql("select N'Keep CASE'", options))
  const cases = [
    ["SELECT 'COLLATE First'", "SELECT 'COLLATE Second'"],
    ["SELECT 'CHECK NOT TRUSTED'", "SELECT 'CHECK'"],
    ["SELECT 'FOREIGN KEY NOT TRUSTED'", "SELECT 'FOREIGN KEY'"],
    ["SELECT 'IDENTITY(1,1)'", "SELECT 'IDENTITY(2,2)'"],
    ["SELECT 'dbo.Orders'", "SELECT 'Orders'"],
    ["SELECT N'[Name]'", "SELECT N'Name'"],
    ["SELECT 'It''s A'", "SELECT 'It''s a'"],
    ['SELECT [Na]]me]', 'SELECT [Name]'],
    ['SELECT [COLLATE First]', 'SELECT [COLLATE Second]'],
  ]
  for (const [left, right] of cases) assert.notEqual(normalizeSchemaSql(left, options), normalizeSchemaSql(right, options))
})

test('ignored details have no inline highlights beside an actual type change', () => {
  const left = '[Name] nvarchar(40) COLLATE Latin1_General_CI_AS NULL'
  const right = 'Name nvarchar(60) COLLATE SQL_Latin1_General_CP1_CI_AS NULL'
  const diff = tokenDiff(left, right, metadata)
  assert.equal(diff.oldSegments.filter(segment => segment.changed).map(segment => segment.text).join(''), '40')
  assert.equal(diff.newSegments.filter(segment => segment.changed).map(segment => segment.text).join(''), '60')
  assert.equal(diff.oldSegments.map(segment => segment.text).join(''), left)
  assert.equal(diff.newSegments.map(segment => segment.text).join(''), right)
  assert.ok(tokenDiff(left, right, strict).oldSegments.some(segment => segment.changed && segment.text.includes('Latin1_General')))
})

const definition = (columns:string[]) => `TABLE [dbo].[Orders]\nCOLUMNS:\n  ${columns.join('\n  ')}\nKEYS:\n  CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)\nCHECKS:\n  CONSTRAINT [CK_Id] CHECK NOT TRUSTED ([Id]>(0))\nFOREIGN KEYS:\n  CONSTRAINT [FK_User] FOREIGN KEY NOT TRUSTED ([Id]) REFERENCES [dbo].[Users] ([Id])\nINDEXES:\n  `
const columnOrder = {sourceColumns:['Id', 'Name'], destinationColumns:['Name', 'Id'], canReorder:true}

test('the diff aligns reordered columns and keeps original line numbers', () => {
  const source = definition(['[Id] int NOT NULL', '[Name] nvarchar(40) COLLATE Latin1_General_CI_AS NULL'])
  const destination = definition(['Name nvarchar(40) COLLATE SQL_Latin1_General_CP1_CI_AS NULL', 'Id int NOT NULL'])
    .replace(/ NOT TRUSTED/g, '').replace(/\[([^\]]+)\]/g, '$1')
  const rows = sideBySideDiff(source, destination, metadata, columnOrder)
  assert.ok(rows.every(row => row.kind === 'same'))
  const id = rows.find(row => row.source?.text.includes('[Id] int'))!
  assert.equal(id.source?.sourceLine, 3); assert.equal(id.destination?.destinationLine, 4)
  assert.equal(id.destination?.text, '  Id int NOT NULL')
  const changed = sideBySideDiff(source, destination.replace('nvarchar(40)', 'nvarchar(60)'), metadata, columnOrder)
  assert.equal(changed.filter(row => row.kind === 'changed').length, 1)
  assert.equal(changed.find(row => row.kind === 'changed')?.source?.sourceLine, 4)
  assert.equal(changed.find(row => row.kind === 'changed')?.destination?.destinationLine, 3)
})

test('reordered multiline computed columns retain their complete expressions', () => {
  const source = definition(['[Id] int NOT NULL', "[Name] AS (CASE WHEN [Id]>0\n    THEN N'positive' ELSE N'zero' END)"])
  const destination = definition(["[Name] AS (CASE WHEN [Id]>0\n    THEN N'positive' ELSE N'zero' END)", '[Id] int NOT NULL'])
  assert.ok(sideBySideDiff(source, destination, metadata, columnOrder).every(row => row.kind === 'same'))
})

test('one trust flag cannot hide the other constraint kind', () => {
  const check = 'CHECK NOT TRUSTED ([Qty]>(0))'
  const foreignKey = 'FOREIGN KEY NOT TRUSTED ([UserId]) REFERENCES [dbo].[Users] ([Id])'
  assert.equal(normalizeSchemaSql(check, {...strict, ignoreWithNocheckOnForeignKeys:true}), check)
  assert.equal(normalizeSchemaSql(foreignKey, {...strict, ignoreWithNocheckOnCheckConstraints:true}), foreignKey)
})

test('ignored wrapping beside a real value change highlights only that value', () => {
  const source = 'SELECT Id,\n  Name\nFROM dbo.Users\nWHERE Active=1;'
  const destination = 'SELECT Id, Name FROM dbo.Users\nWHERE Active=2;'
  const rows = sideBySideDiff(source, destination, {...strict, ignoreWhitespace:true})
  assert.deepEqual(rows.filter(row => row.sourceChanged).map(row => row.source?.text), ['WHERE Active=1;'])
  assert.deepEqual(rows.filter(row => row.destinationChanged).map(row => row.destination?.text), ['WHERE Active=2;'])
  assert.equal(rows.flatMap(row => row.sourceSegments || []).filter(segment => segment.changed).map(segment => segment.text).join(''), '1')
  assert.equal(rows.flatMap(row => row.destinationSegments || []).filter(segment => segment.changed).map(segment => segment.text).join(''), '2')
})

test('multiline literal edits stay highlighted when metadata and formatting are ignored', () => {
  const rows = sideBySideDiff("SELECT N'begin\nCOLLATE First\nend'", "SELECT N'begin\nCOLLATE Second\nend'", {...metadata, ignoreWhitespace:true, ignoreCase:true, ignoreComments:true})
  assert.equal(rows.find(row => row.sourceChanged)?.source?.text, 'COLLATE First')
  assert.equal(rows.find(row => row.destinationChanged)?.destination?.text, 'COLLATE Second')
  assert.equal(rows.flatMap(row => row.sourceSegments || []).filter(segment => segment.changed).map(segment => segment.text).join(''), 'COLLATE First')
})
