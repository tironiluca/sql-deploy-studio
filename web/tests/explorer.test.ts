import { test } from 'node:test'
import assert from 'node:assert/strict'
import type { DatabaseCatalog, DatabaseColumn, DatabaseObject, DatabaseParameter } from '../src/api'
import { columnBindings, completionContext, objectKey, sqlSuggestions } from '../src/sql/completion'
import {
  canScript, catalogObjects, deleteTemplate, dropScript, executeScript, functionSelectScript, insertTemplate, newObjectLabel, newObjectScript,
  objectActionGroups, objectScript, objectScriptActions, objectTypes, relationshipGroups, relationshipQuery, selectTopScript, updateTemplate,
} from '../src/sql/explorer'

const catalog:DatabaseCatalog = {
  tables:[{ schema:'dbo', name:'Orders', columnCount:2 }],
  views:[{ schema:'dbo', name:'ActiveOrders' }],
  routines:[
    { schema:'dbo', name:'GetOrders', type:'tableFunction' },
    { schema:'dbo', name:'OrderCount', type:'scalarFunction' },
    { schema:'dbo', name:'PurgeOrders', type:'procedure' },
  ],
  userDefinedTypes:[
    { schema:'dbo', name:'Email', type:'userDefinedType', baseType:'nvarchar(200)', isNullable:false },
    { schema:'dbo', name:'Orders', type:'tableType', baseType:null, isNullable:true },
  ],
  synonyms:[{ schema:'dbo', name:'RemoteOrders', baseObjectName:'[Other].[dbo].[Orders]' }],
}
const objects = catalogObjects(catalog)
const find = (type:DatabaseObject['type'], name:string) => objects.find(o => o.type === type && o.name === name)!
const columns = new Map([[objectKey(find('tableFunction', 'GetOrders')), [{ ordinal:1, name:'OrderId', type:'int', isNullable:false }]]])
function suggest(sql:string) {
  const offset = sql.indexOf('|')
  return sqlSuggestions(completionContext(sql.replace('|', ''), offset, objects), objects, columns)
}

test('the catalog flattens into every object category and tolerates an older catalog without types', () => {
  assert.deepEqual([...new Set(objects.map(o => o.type))].sort(), [...objectTypes].sort())
  assert.equal(objects.length, 8)
  assert.deepEqual(catalogObjects({ tables:[], views:[], routines:[] }), [])
})

test('a table and a table type with the same name have different keys', () => {
  assert.notEqual(objectKey(find('table', 'Orders')), objectKey(find('tableType', 'Orders')))
})

test('a table-valued function resolves aliased columns past its argument list', () => {
  const sql = 'SELECT f.| FROM dbo.GetOrders(1, (SELECT 2), \'x)\') f'
  const offset = sql.indexOf('|')
  const bindings = columnBindings(completionContext(sql.replace('|', ''), offset, objects))
  assert.deepEqual(bindings.map(b => [b.object.name, b.alias]), [['GetOrders', 'f']])
  assert.deepEqual(suggest(sql).map(s => s.label), ['OrderId'])
})

test('a scalar function or procedure in FROM never becomes a column source', () => {
  for (const sql of ['SELECT f.| FROM dbo.OrderCount(1) f', 'SELECT f.| FROM dbo.PurgeOrders f'])
    assert.deepEqual(columnBindings(completionContext(sql.replace('|', ''), sql.indexOf('|'), objects)), [])
})

test('relation positions offer only things that can be selected from', () => {
  const kinds = new Set(suggest('SELECT * FROM |').filter(s => s.detail.includes('·')).map(s => s.kind))
  assert.deepEqual([...kinds].sort(), ['synonym', 'table', 'tableFunction', 'view'])
})

test('table-valued functions are inserted as calls and procedures as plain names', () => {
  const items = suggest('SELECT * FROM dbo.|')
  assert.equal(items.find(s => s.label === 'GetOrders')?.insertText, '[GetOrders]($0)')
  assert.equal(items.find(s => s.label === 'GetOrders')?.snippet, true)
  const outside = suggest('| ')
  assert.equal(outside.find(s => s.label === 'dbo.PurgeOrders')?.insertText, '[dbo].[PurgeOrders]')
  assert.equal(outside.find(s => s.label === 'dbo.PurgeOrders')?.snippet, false)
})

test('every object type has a creation template and only routines and views can be scripted', () => {
  for (const type of objectTypes) assert.match(newObjectScript(type), /^CREATE [A-Z ]+ \[dbo\]\.\[New\w+\]/)
  assert.deepEqual(objects.filter(canScript).map(o => o.type).sort(), ['procedure', 'scalarFunction', 'tableFunction', 'view'])
})

test('procedures, functions and views offer all four scripts and every other kind only DROP', () => {
  const actions = (type:DatabaseObject['type']) => objectScriptActions(objects.find(o => o.type === type)!).map(item => item.action)
  for (const type of ['procedure', 'scalarFunction', 'tableFunction', 'view'] as const) assert.deepEqual(actions(type), ['create', 'alter', 'createOrAlter', 'drop'])
  for (const type of ['table', 'userDefinedType', 'tableType', 'synonym'] as const) assert.deepEqual(actions(type), ['drop'])
})

test('DROP uses the statement for the kind of object and quotes the name', () => {
  const drop = (type:DatabaseObject['type']) => dropScript({ schema:'sales', name:'Odd]Name', type }).trimEnd()
  assert.equal(drop('procedure'), 'DROP PROCEDURE [sales].[Odd]]Name];\nGO')
  assert.deepEqual(Object.fromEntries(objectTypes.map(type => [type, drop(type).split(' ')[1]])), {
    table:'TABLE', view:'VIEW', procedure:'PROCEDURE', scalarFunction:'FUNCTION', tableFunction:'FUNCTION', userDefinedType:'TYPE', tableType:'TYPE', synonym:'SYNONYM',
  })
})

test('the new-object menu names the kind of object', () => {
  assert.deepEqual(objectTypes.map(newObjectLabel), ['New table', 'New view', 'New stored procedure', 'New scalar function', 'New table-valued function', 'New data type', 'New table type', 'New synonym'])
})

const orders = { schema:'dbo', name:'Orders', type:'table' } as const
const column = (ordinal:number, name:string, type:string, isNullable:boolean, flags:Partial<DatabaseColumn> = {}):DatabaseColumn => ({ ordinal, name, type, isNullable, ...flags })
const orderColumns = [
  column(1, 'Id', 'int', false, { isIdentity:true }), column(2, 'Name', 'nvarchar(50)', true), column(3, 'Total', 'int', false),
  column(4, 'Doubled', 'int', true, { isComputed:true }), column(5, 'Version', 'timestamp', false),
]
const parameter = (ordinal:number, name:string | null, type:string, isOutput = false):DatabaseParameter => ({ ordinal, name, type, isOutput })

test('the menu offers what each kind of object supports, in groups', () => {
  const labels = (type:DatabaseObject['type']) => objectActionGroups(objects.find(o => o.type === type)!).map(group => group.map(item => item.label))
  const scripts = ['Script as CREATE', 'Script as ALTER', 'Script as CREATE OR ALTER', 'Script as DROP']
  assert.deepEqual(labels('table'), [['Select top 1000 rows', 'Script as INSERT', 'Script as UPDATE', 'Script as DELETE'], ['Script as DROP'], ['Copy name']])
  assert.deepEqual(labels('view'), [['Select top 1000 rows'], scripts, ['Copy name']])
  assert.deepEqual(labels('procedure'), [['Script as EXECUTE'], scripts, ['Copy name']])
  assert.deepEqual(labels('scalarFunction'), [['Script as SELECT'], scripts, ['Copy name']])
  assert.deepEqual(labels('tableFunction'), [['Script as SELECT'], scripts, ['Copy name']])
  for (const type of ['userDefinedType', 'tableType', 'synonym'] as const) assert.deepEqual(labels(type), [['Script as DROP'], ['Copy name']])
})

test('SELECT TOP lists every column, and falls back to * when none are visible', () => {
  assert.equal(selectTopScript(orders, [column(1, 'Id', 'int', false), column(2, 'Odd]Name', 'int', true)]), 'SELECT TOP (1000)\n    [Id],\n    [Odd]]Name]\nFROM [dbo].[Orders];\n')
  assert.equal(selectTopScript(orders, []), 'SELECT TOP (1000)\n    *\nFROM [dbo].[Orders];\n')
})

test('INSERT and UPDATE templates leave out columns the database generates and annotate the rest', () => {
  assert.equal(insertTemplate(orders, orderColumns), [
    'INSERT INTO [dbo].[Orders] (', '    [Name],', '    [Total]', ')', 'VALUES (', '    NULL, -- nvarchar(50) NULL', '    NULL -- int NOT NULL', ');', '',
  ].join('\n'))
  assert.equal(updateTemplate(orders, orderColumns), [
    'UPDATE [dbo].[Orders]', 'SET', '    [Name] = NULL, -- nvarchar(50) NULL', '    [Total] = NULL -- int NOT NULL', 'WHERE <condition>;', '',
  ].join('\n'))
  assert.equal(insertTemplate(orders, [orderColumns[0], orderColumns[4]]), 'INSERT INTO [dbo].[Orders]\nDEFAULT VALUES;\n')
})

test('UPDATE and DELETE keep a placeholder condition that cannot run unedited', () => {
  assert.match(updateTemplate(orders, orderColumns), /\nWHERE <condition>;\n$/)
  assert.equal(deleteTemplate(orders), 'DELETE FROM [dbo].[Orders]\nWHERE <condition>;\n')
})

test('a table without scriptable columns reports why instead of producing a misleading script', () => {
  assert.throws(() => insertTemplate(orders, []), /No columns of dbo\.Orders are visible/)
  assert.throws(() => updateTemplate(orders, []), /No columns of dbo\.Orders are visible/)
  assert.throws(() => updateTemplate(orders, [orderColumns[0], orderColumns[4]]), /nothing to update/)
})

test('EXECUTE declares each argument, passes it by name and marks output arguments', () => {
  const purge = find('procedure', 'PurgeOrders')
  assert.equal(executeScript(purge, [parameter(1, '@Id', 'int'), parameter(2, '@Total', 'decimal(18,2)', true)]),
    'DECLARE @Id int = NULL;\nDECLARE @Total decimal(18,2) = NULL;\n\nEXEC [dbo].[PurgeOrders]\n    @Id = @Id,\n    @Total = @Total OUTPUT;\n')
  assert.equal(executeScript(purge, []), 'EXEC [dbo].[PurgeOrders];\n')
})

test('functions are called with their arguments and ignore the return value', () => {
  const returnValue = parameter(0, null, 'int')
  assert.equal(functionSelectScript(find('scalarFunction', 'OrderCount'), [returnValue, parameter(1, '@Status', 'nvarchar(20)')]),
    'DECLARE @Status nvarchar(20) = NULL;\n\nSELECT [dbo].[OrderCount](@Status) AS [Result];\n')
  assert.equal(functionSelectScript(find('scalarFunction', 'OrderCount'), [returnValue]), 'SELECT [dbo].[OrderCount]() AS [Result];\n')
  assert.equal(functionSelectScript(find('tableFunction', 'GetOrders'), [parameter(1, '@Id', 'int'), parameter(2, '@Take', 'int')]),
    'DECLARE @Id int = NULL;\nDECLARE @Take int = NULL;\n\nSELECT *\nFROM [dbo].[GetOrders](@Id, @Take);\n')
})

test('each action asks only for the metadata its script needs', async () => {
  const calls:string[] = []
  const source = {
    loadColumns: async () => { calls.push('columns'); return orderColumns },
    loadParameters: async () => { calls.push('parameters'); return [parameter(1, '@Id', 'int')] },
    loadScript: async (_object:DatabaseObject, action:string) => { calls.push(`script ${action}`); return `-- ${action}` },
  }
  const table = find('table', 'Orders')
  for (const action of ['selectTop', 'insert', 'update'] as const) await objectScript(table, action, source)
  await objectScript(table, 'delete', source)
  await objectScript(table, 'drop', source)
  await objectScript(find('procedure', 'PurgeOrders'), 'execute', source)
  await objectScript(find('tableFunction', 'GetOrders'), 'select', source)
  assert.equal(await objectScript(find('view', 'ActiveOrders'), 'createOrAlter', source), '-- createOrAlter')
  assert.deepEqual(calls, ['columns', 'columns', 'columns', 'parameters', 'parameters', 'script createOrAlter'])
})

test('native catalogs suggest engine-specific identifiers, keywords and LIMIT', () => {
  for (const engine of ['postgresql', 'mysql'] as const) {
    const objects = catalogObjects({ ...catalog, engine })
    const pg = engine === 'postgresql'
    const name = pg ? '"dbo"."Orders"' : '`dbo`.`Orders`'
    const sql = `SELECT o. FROM ${name} AS o`
    const context = completionContext(sql, sql.indexOf('.') + 1, objects)
    const columns = new Map([[objectKey(objects[0]), [column(1, 'Odd"`', 'integer', false)]]])
    assert.equal(sqlSuggestions(context, objects, columns)[0].insertText, pg ? '"Odd""`"' : '`Odd"```')
    const suggestions = sqlSuggestions(completionContext('', 0, objects), objects, columns)
    assert.equal(suggestions.find(s => s.label === 'dbo.Orders')?.insertText, name)
    assert.ok(suggestions.some(s => s.label === 'select-limit'))
    assert.ok(!suggestions.some(s => ['TOP', 'GETDATE', 'select-top'].includes(s.label)))
    const ignored = pg ? 'SELECT $body$ FROM dbo.Orders' : 'SELECT 1 # FROM dbo.Orders'
    assert.ok(completionContext(ignored, ignored.length, objects).suppressed)
  }
})

test('native table scripts support CREATE, LIMIT, editable timestamps and safe predicates', () => {
  const pg = { ...orders, engine:'postgresql' as const }
  const mysql = { ...orders, engine:'mysql' as const }
  assert.deepEqual(objectScriptActions(pg).map(item => item.action), ['create', 'drop'])
  assert.equal(selectTopScript(pg, [orderColumns[0]]), 'SELECT\n    "Id"\nFROM "dbo"."Orders"\nLIMIT 1000;\n')
  assert.equal(insertTemplate(mysql, [orderColumns[0]]), 'INSERT INTO `dbo`.`Orders` () VALUES ();\n')
  assert.match(insertTemplate(pg, orderColumns), /"Version"/)
  assert.match(updateTemplate(mysql, orderColumns), /`Version` = NULL.*\nWHERE <condition>;/)
  assert.equal(deleteTemplate(pg), 'DELETE FROM "dbo"."Orders"\nWHERE <condition>;\n')
  assert.equal(dropScript(mysql), 'DROP TABLE `dbo`.`Orders`;\n')
  assert.match(newObjectScript('procedure', 'postgresql'), /LANGUAGE plpgsql/)
  assert.match(newObjectScript('scalarFunction', 'mysql'), /DETERMINISTIC RETURN/)
})

test('routine calls include unnamed and INOUT inputs, delegate native DROP and expose supported actions', async () => {
  const pg = { ...find('tableFunction', 'GetOrders'), engine:'postgresql' as const }
  const mysql = { ...find('procedure', 'PurgeOrders'), engine:'mysql' as const }
  const params = [parameter(1, null, 'int'), { ...parameter(2, 'id', 'int', true), isInputOutput:true }, parameter(3, 'result', 'int', true)]
  assert.equal(functionSelectScript(pg, params), 'SELECT *\nFROM "dbo"."GetOrders"(NULL, NULL);\n')
  assert.equal(executeScript(mysql, params), 'CALL `dbo`.`PurgeOrders`(NULL, @out2, @out3);\n')
  assert.deepEqual(objectScriptActions(mysql).map(item => item.action), ['create', 'drop'])
  assert.equal(objectScriptActions(pg)[1].label, 'Script as CREATE OR REPLACE')
  const script = await objectScript(pg, 'drop', {
    loadParameters:async () => [], loadColumns:async () => [],
    loadScript:async (item, action) => `${action} ${item.name}(integer, integer)`,
  })
  assert.equal(script, 'drop GetOrders(integer, integer)')
})

test('relationship queries keep composite foreign keys together by source table', () => {
  const key = { foreignKeyName:'fk', fromSchema:'sales', fromTable:'orders', fromColumn:'user', toSchema:'sales', toTable:'people', toColumn:'id', isDisabled:false }
  const groups = relationshipGroups([key, { ...key, fromColumn:'company', toColumn:'org' }, { ...key, fromTable:'returns' }])
  assert.deepEqual(groups.map(group => group.length), [2, 1])
  assert.match(relationshipQuery(groups[0], 'postgresql'), /ON src\."user" = ref\."id"\n    AND src\."company" = ref\."org"\nLIMIT 1000;/)
  assert.match(relationshipQuery(groups[1], 'mysql'), /FROM `sales`\.`returns` AS src/)
  assert.match(relationshipQuery(groups[0], 'sqlserver'), /^SELECT TOP \(1000\)/)
})

test('PostgreSQL binding folds only unquoted names and preserves quoted case', () => {
  const lower = { ...orders, schema:'public', name:'orders', engine:'postgresql' as const }
  const upper = { ...lower, name:'Orders' }
  const bindings = (sql:string) => completionContext(sql, 0, [lower, upper]).bindings.map(binding => binding.object.name)
  assert.deepEqual(bindings('SELECT * FROM public.Orders'), ['orders'])
  assert.deepEqual(bindings('SELECT * FROM public."Orders"'), ['Orders'])
  assert.deepEqual(bindings('SELECT * FROM public."ORDERS"'), [])
  const sql = 'SELECT A. FROM public.orders A'
  assert.equal(columnBindings(completionContext(sql, sql.indexOf('.') + 1, [lower, upper]))[0].object.name, 'orders')
})
