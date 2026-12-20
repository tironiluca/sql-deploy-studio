import type { DatabaseEngine } from '../connections'
import type { DatabaseRelationship, DatabaseCatalog, DatabaseColumn, DatabaseObject, DatabaseParameter, DatabaseScriptAction } from '../api'
import { qualifiedName, quoteIdentifier } from './completion'
import { generatedColumnReason } from './insertScript'

export const objectTypes:DatabaseObject['type'][] = ['table', 'view', 'procedure', 'scalarFunction', 'tableFunction', 'userDefinedType', 'tableType', 'synonym']
export const objectLabels:Record<DatabaseObject['type'], string> = {
  table:'Tables', view:'Views', procedure:'Stored procedures', scalarFunction:'Scalar functions', tableFunction:'Table-valued functions',
  userDefinedType:'User-defined data types', tableType:'User-defined table types', synonym:'Synonyms',
}
export const objectNames:Record<DatabaseObject['type'], string> = {
  table:'table', view:'view', procedure:'stored procedure', scalarFunction:'scalar function', tableFunction:'table-valued function',
  userDefinedType:'data type', tableType:'table type', synonym:'synonym',
}
export function catalogObjects(catalog:DatabaseCatalog, engine:DatabaseEngine = catalog.engine ?? 'sqlserver'):DatabaseObject[] {
  return [
    ...catalog.tables.map(t => ({ ...t, type:'table' as const })),
    ...catalog.views.map(v => ({ ...v, type:'view' as const })),
    ...(catalog.routines ?? []),
    ...(catalog.userDefinedTypes ?? []),
    ...(catalog.synonyms ?? []).map(s => ({ ...s, type:'synonym' as const })),
  ].map(item => ({ ...item, engine }))
}
const native = (object:DatabaseObject) => !!object.engine && object.engine !== 'sqlserver'
export const isFunction = (object:DatabaseObject) => object.type === 'scalarFunction' || object.type === 'tableFunction'
export const hasParameters = (object:DatabaseObject) => object.type === 'procedure' || isFunction(object)
export const hasColumns = (object:DatabaseObject) => ['table', 'view', 'tableFunction', 'tableType'].includes(object.type)
export const canScript = (object:DatabaseObject) => hasParameters(object) || object.type === 'view'

// Only offer actions supported by the selected engine's catalog and script endpoint.
export const scriptActions:{ action:DatabaseScriptAction, label:string }[] = [
  { action:'create', label:'Script as CREATE' }, { action:'alter', label:'Script as ALTER' },
  { action:'createOrAlter', label:'Script as CREATE OR ALTER' }, { action:'drop', label:'Script as DROP' },
]
export function objectScriptActions(object:DatabaseObject) {
  if (!native(object)) return canScript(object) ? scriptActions : scriptActions.filter(item => item.action === 'drop')
  const replace = object.type === 'view' || (object.engine === 'postgresql' && hasParameters(object))
  return scriptActions.filter(({action}) => action === 'drop'
    || (action === 'create' && (canScript(object) || object.type === 'table'))
    || (action === 'createOrAlter' && replace))
    .map(item => item.action === 'createOrAlter' ? { ...item, label:'Script as CREATE OR REPLACE' } : item)
}
const dropKeywords:Record<DatabaseObject['type'], string> = {
  table:'TABLE', view:'VIEW', procedure:'PROCEDURE', scalarFunction:'FUNCTION', tableFunction:'FUNCTION',
  userDefinedType:'TYPE', tableType:'TYPE', synonym:'SYNONYM',
}
export const dropScript = (object:DatabaseObject) => `DROP ${dropKeywords[object.type]} ${qualifiedName(object)};\n${native(object) ? '' : 'GO\n'}`

// The object menu groups what you can do with an object: query or call it, script its definition,
// copy its name. Scripts for the first group are templates built here from the object's columns or
// parameters, so they work even when the definition is hidden; they open in a new tab and never run.
export type ObjectAction = DatabaseScriptAction | 'selectTop' | 'select' | 'insert' | 'update' | 'delete' | 'execute' | 'copyName'
export type ObjectActionItem = { action:ObjectAction, label:string }
export const selectTopRows = 1000
const selectTop:ObjectActionItem = { action:'selectTop', label:`Select top ${selectTopRows} rows` }
const selectFrom:ObjectActionItem = { action:'select', label:'Script as SELECT' }
const useActions:Record<DatabaseObject['type'], ObjectActionItem[]> = {
  table:[selectTop, { action:'insert', label:'Script as INSERT' }, { action:'update', label:'Script as UPDATE' }, { action:'delete', label:'Script as DELETE' }],
  view:[selectTop], procedure:[{ action:'execute', label:'Script as EXECUTE' }], scalarFunction:[selectFrom], tableFunction:[selectFrom],
  userDefinedType:[], tableType:[], synonym:[],
}
const copyName:ObjectActionItem = { action:'copyName', label:'Copy name' }
export const objectActionGroups = (object:DatabaseObject):ObjectActionItem[][] =>
  [useActions[object.type].map(item => native(object) && item.action === 'execute' ? { ...item, label:'Script as CALL' } : item),
    objectScriptActions(object), [copyName]].filter(group => group.length)

type ScriptSource = {
  loadColumns:(object:DatabaseObject) => Promise<DatabaseColumn[]>, loadParameters:(object:DatabaseObject) => Promise<DatabaseParameter[]>,
  loadScript:(object:DatabaseObject, action:DatabaseScriptAction) => Promise<string>,
}
// Builds the script an action opens in a new tab. Rejects when the server cannot supply what it needs.
export async function objectScript(object:DatabaseObject, action:Exclude<ObjectAction, 'copyName'>, source:ScriptSource):Promise<string> {
  switch (action) {
    case 'selectTop': return selectTopScript(object, await source.loadColumns(object))
    case 'insert': return insertTemplate(object, await source.loadColumns(object))
    case 'update': return updateTemplate(object, await source.loadColumns(object))
    case 'delete': return deleteTemplate(object)
    case 'execute': return executeScript(object, await source.loadParameters(object))
    case 'select': return functionSelectScript(object, await source.loadParameters(object))
    case 'drop': return native(object) && hasParameters(object) ? source.loadScript(object, action) : dropScript(object)
    default: return source.loadScript(object, action)
  }
}

const settableColumns = (columns:DatabaseColumn[], engine?:DatabaseEngine) => columns.filter(column => !generatedColumnReason(column, engine))
const columnType = (column:DatabaseColumn) => `${column.type.replace(/[\r\n]/g, ' ')} ${column.isNullable ? 'NULL' : 'NOT NULL'}`
function requireColumns(object:DatabaseObject, columns:DatabaseColumn[]) {
  if (!columns.length) throw new Error(`No columns of ${object.schema}.${object.name} are visible, so it cannot be scripted.`)
}
// One indented line per item with the comma before the trailing comment, so the last line stays valid SQL.
const listLines = (items:{ text:string, note?:string }[]) =>
  items.map(({ text, note }, index) => `    ${text}${index < items.length - 1 ? ',' : ''}${note ? ` -- ${note}` : ''}`).join('\n')

export function selectTopScript(object:DatabaseObject, columns:DatabaseColumn[]):string {
  const list = columns.length ? listLines(columns.map(column => ({ text:quoteIdentifier(column.name, object.engine) }))) : '    *'
  if (native(object)) return `SELECT\n${list}\nFROM ${qualifiedName(object)}\nLIMIT ${selectTopRows};\n`
  return `SELECT TOP (${selectTopRows})\n${list}\nFROM ${qualifiedName(object)};\n`
}

// The values are NULL placeholders annotated with the column type. WHERE <condition> is not valid SQL,
// so an UPDATE or DELETE that was never edited fails to parse instead of touching every row.
export function insertTemplate(object:DatabaseObject, columns:DatabaseColumn[]):string {
  requireColumns(object, columns)
  const target = qualifiedName(object), settable = settableColumns(columns, object.engine)
  if (!settable.length) return object.engine === 'mysql' ? `INSERT INTO ${target} () VALUES ();\n` : `INSERT INTO ${target}\nDEFAULT VALUES;\n`
  return `INSERT INTO ${target} (\n${listLines(settable.map(column => ({ text:quoteIdentifier(column.name, object.engine) })))}\n)\nVALUES (\n${listLines(settable.map(column => ({ text:'NULL', note:columnType(column) })))}\n);\n`
}

export function updateTemplate(object:DatabaseObject, columns:DatabaseColumn[]):string {
  requireColumns(object, columns)
  const settable = settableColumns(columns, object.engine)
  if (!settable.length) throw new Error(`Every column of ${object.schema}.${object.name} is generated by the database, so there is nothing to update.`)
  return `UPDATE ${qualifiedName(object)}\nSET\n${listLines(settable.map(column => ({ text:`${quoteIdentifier(column.name, object.engine)} = NULL`, note:columnType(column) })))}\nWHERE <condition>;\n`
}

export const deleteTemplate = (object:DatabaseObject) => `DELETE FROM ${qualifiedName(object)}\nWHERE <condition>;\n`

// Ordinal 0 is a function's return value, which has no name and is not an argument.
const argumentsOf = (parameters:DatabaseParameter[]) => parameters.filter(parameter => parameter.name && parameter.ordinal > 0)
const declarations = (parameters:DatabaseParameter[]) => parameters.map(parameter => `DECLARE ${parameter.name} ${parameter.type} = NULL;`).join('\n')

export function executeScript(object:DatabaseObject, parameters:DatabaseParameter[]):string {
  const target = qualifiedName(object), args = argumentsOf(parameters)
  if (native(object)) {
    const values = parameters.filter(p => p.ordinal > 0).map(p => object.engine === 'mysql' && p.isOutput ? `@out${p.ordinal}` : 'NULL')
    return `CALL ${target}(${values.join(', ')});\n`
  }
  if (!args.length) return `EXEC ${target};\n`
  const list = args.map((parameter, index) => `    ${parameter.name} = ${parameter.name}${parameter.isOutput ? ' OUTPUT' : ''}${index < args.length - 1 ? ',' : ''}`).join('\n')
  return `${declarations(args)}\n\nEXEC ${target}\n${list};\n`
}

export function functionSelectScript(object:DatabaseObject, parameters:DatabaseParameter[]):string {
  const target = qualifiedName(object), args = argumentsOf(parameters)
  if (native(object)) {
    const values = parameters.filter(p => p.ordinal > 0 && (!p.isOutput || p.isInputOutput)).map(() => 'NULL')
    const call = `${target}(${values.join(', ')})`
    return object.type === 'tableFunction' ? `SELECT *\nFROM ${call};\n` : `SELECT ${call} AS ${quoteIdentifier('Result', object.engine)};\n`
  }
  const call = `${target}(${args.map(parameter => parameter.name).join(', ')})`
  return `${args.length ? `${declarations(args)}\n\n` : ''}${object.type === 'tableFunction' ? `SELECT *\nFROM ${call};` : `SELECT ${call} AS [Result];`}\n`
}

export const newObjectLabel = (type:DatabaseObject['type']) => `New ${objectNames[type]}`

export function newObjectScript(type:DatabaseObject['type'], engine:DatabaseEngine = 'sqlserver'):string {
  if (engine !== 'sqlserver') {
    const pg = engine === 'postgresql'
    const id = (name:string) => quoteIdentifier(name, engine)
    switch (type) {
      case 'table': return `CREATE TABLE ${id('new_table')} (\n    id integer NOT NULL PRIMARY KEY\n);\n`
      case 'view': return `CREATE VIEW ${id('new_view')} AS\nSELECT 1 AS example_value;\n`
      case 'procedure': return pg
        ? `CREATE PROCEDURE ${id('new_procedure')}(IN input_id integer)\nLANGUAGE plpgsql AS $$\nBEGIN\n    RAISE NOTICE '%', input_id;\nEND;\n$$;\n`
        : `CREATE PROCEDURE ${id('new_procedure')}(IN input_id integer)\nSELECT input_id AS id;\n`
      case 'scalarFunction': return `CREATE FUNCTION ${id('new_function')}(input_id integer)\nRETURNS integer\n${pg ? 'LANGUAGE sql AS $$ SELECT input_id $$' : 'DETERMINISTIC RETURN input_id'};\n`
      case 'tableFunction': return `CREATE FUNCTION ${id('new_table_function')}(input_id integer)\nRETURNS TABLE(id integer)\nLANGUAGE sql AS $$ SELECT input_id $$;\n`
      case 'userDefinedType': return `CREATE TYPE ${id('new_type')} AS ENUM ('first', 'second');\n`
      default: throw new Error('No creation template is available for this object type.')
    }
  }
  const name = qualifiedName({ schema:'dbo', name:{ table:'NewTable', view:'NewView', procedure:'NewProcedure', scalarFunction:'NewScalarFunction', tableFunction:'NewTableFunction', userDefinedType:'NewDataType', tableType:'NewTableType', synonym:'NewSynonym' }[type], type })
  const scripts:Record<DatabaseObject['type'], string> = {
    table:`CREATE TABLE ${name} (\n    [Id] int NOT NULL PRIMARY KEY\n);`,
    view:`CREATE VIEW ${name}\nAS\n    SELECT 1 AS [Value];`,
    procedure:`CREATE PROCEDURE ${name}\n    @Id int\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT @Id AS [Id];\nEND;`,
    scalarFunction:`CREATE FUNCTION ${name} (@Value int)\nRETURNS int\nAS\nBEGIN\n    RETURN @Value;\nEND;`,
    tableFunction:`CREATE FUNCTION ${name} (@Id int)\nRETURNS TABLE\nAS\nRETURN (\n    SELECT @Id AS [Id]\n);`,
    userDefinedType:`CREATE TYPE ${name} FROM nvarchar(100) NOT NULL;`,
    tableType:`CREATE TYPE ${name} AS TABLE (\n    [Id] int NOT NULL\n);`,
    synonym:`CREATE SYNONYM ${name} FOR [dbo].[ExistingObject];`,
  }
  return `${scripts[type]}\nGO\n`
}

// Group all columns of a composite key before generating its JOIN predicate.
export function relationshipGroups(rows:DatabaseRelationship[]) {
  const groups = new Map<string, DatabaseRelationship[]>()
  for (const row of rows) {
    const id = JSON.stringify([row.fromSchema, row.fromTable, row.foreignKeyName, row.toSchema, row.toTable])
    if (!groups.has(id)) groups.set(id, [])
    groups.get(id)!.push(row)
  }
  return [...groups.values()]
}

export function relationshipQuery(key:DatabaseRelationship[], engine:DatabaseEngine) {
  const { fromSchema, fromTable, toSchema, toTable } = key[0]
  const quote = (name:string) => quoteIdentifier(name, engine)
  const from = `${quote(fromSchema)}.${quote(fromTable)}`
  const to = `${quote(toSchema)}.${quote(toTable)}`
  const matches = key.map(row => `src.${quote(row.fromColumn)} = ref.${quote(row.toColumn)}`).join('\n    AND ')
  const first = engine === 'sqlserver' ? 'TOP (1000) ' : ''
  const limit = engine === 'sqlserver' ? '' : '\nLIMIT 1000'
  return `SELECT ${first}src.*, ref.*\nFROM ${from} AS src\nJOIN ${to} AS ref\n    ON ${matches}${limit};\n`
}
