import type { DatabaseCatalog, DatabaseColumn, DatabaseObject, DatabaseParameter, DatabaseScriptAction } from '../api'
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
export function catalogObjects(catalog:DatabaseCatalog):DatabaseObject[] {
  return [
    ...catalog.tables.map(t => ({ ...t, type:'table' as const })),
    ...catalog.views.map(v => ({ ...v, type:'view' as const })),
    ...catalog.routines,
    ...(catalog.userDefinedTypes ?? []),
    ...(catalog.synonyms ?? []).map(s => ({ ...s, type:'synonym' as const })),
  ]
}
export const isFunction = (object:DatabaseObject) => object.type === 'scalarFunction' || object.type === 'tableFunction'
export const hasParameters = (object:DatabaseObject) => object.type === 'procedure' || isFunction(object)
export const hasColumns = (object:DatabaseObject) => ['table', 'view', 'tableFunction', 'tableType'].includes(object.type)
export const canScript = (object:DatabaseObject) => hasParameters(object) || object.type === 'view'

// Procedures, functions and views are scripted from their stored definition on the server. Every
// other kind can only be dropped, and a drop needs just the name, so it is built here and works
// even when the definition is hidden or encrypted.
export const scriptActions:{ action:DatabaseScriptAction, label:string }[] = [
  { action:'create', label:'Script as CREATE' }, { action:'alter', label:'Script as ALTER' },
  { action:'createOrAlter', label:'Script as CREATE OR ALTER' }, { action:'drop', label:'Script as DROP' },
]
export const objectScriptActions = (object:DatabaseObject) => canScript(object) ? scriptActions : scriptActions.filter(item => item.action === 'drop')
const dropKeywords:Record<DatabaseObject['type'], string> = {
  table:'TABLE', view:'VIEW', procedure:'PROCEDURE', scalarFunction:'FUNCTION', tableFunction:'FUNCTION',
  userDefinedType:'TYPE', tableType:'TYPE', synonym:'SYNONYM',
}
export const dropScript = (object:DatabaseObject) => `DROP ${dropKeywords[object.type]} ${qualifiedName(object)};\nGO\n`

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
  [useActions[object.type], objectScriptActions(object), [copyName]].filter(group => group.length)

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
    case 'drop': return dropScript(object)
    default: return source.loadScript(object, action)
  }
}

const settableColumns = (columns:DatabaseColumn[]) => columns.filter(column => !generatedColumnReason(column))
const columnType = (column:DatabaseColumn) => `${column.type} ${column.isNullable ? 'NULL' : 'NOT NULL'}`
function requireColumns(object:DatabaseObject, columns:DatabaseColumn[]) {
  if (!columns.length) throw new Error(`No columns of ${object.schema}.${object.name} are visible, so it cannot be scripted.`)
}
// One indented line per item with the comma before the trailing comment, so the last line stays valid SQL.
const listLines = (items:{ text:string, note?:string }[]) =>
  items.map(({ text, note }, index) => `    ${text}${index < items.length - 1 ? ',' : ''}${note ? ` -- ${note}` : ''}`).join('\n')

export function selectTopScript(object:DatabaseObject, columns:DatabaseColumn[]):string {
  const list = columns.length ? listLines(columns.map(column => ({ text:quoteIdentifier(column.name) }))) : '    *'
  return `SELECT TOP (${selectTopRows})\n${list}\nFROM ${qualifiedName(object)};\n`
}

// The values are NULL placeholders annotated with the column type. WHERE <condition> is not valid SQL,
// so an UPDATE or DELETE that was never edited fails to parse instead of touching every row.
export function insertTemplate(object:DatabaseObject, columns:DatabaseColumn[]):string {
  requireColumns(object, columns)
  const target = qualifiedName(object), settable = settableColumns(columns)
  if (!settable.length) return `INSERT INTO ${target}\nDEFAULT VALUES;\n`
  return `INSERT INTO ${target} (\n${listLines(settable.map(column => ({ text:quoteIdentifier(column.name) })))}\n)\nVALUES (\n${listLines(settable.map(column => ({ text:'NULL', note:columnType(column) })))}\n);\n`
}

export function updateTemplate(object:DatabaseObject, columns:DatabaseColumn[]):string {
  requireColumns(object, columns)
  const settable = settableColumns(columns)
  if (!settable.length) throw new Error(`Every column of ${object.schema}.${object.name} is generated by the database, so there is nothing to update.`)
  return `UPDATE ${qualifiedName(object)}\nSET\n${listLines(settable.map(column => ({ text:`${quoteIdentifier(column.name)} = NULL`, note:columnType(column) })))}\nWHERE <condition>;\n`
}

export const deleteTemplate = (object:DatabaseObject) => `DELETE FROM ${qualifiedName(object)}\nWHERE <condition>;\n`

// Ordinal 0 is a function's return value, which has no name and is not an argument.
const argumentsOf = (parameters:DatabaseParameter[]) => parameters.filter(parameter => parameter.name && parameter.ordinal > 0)
const declarations = (parameters:DatabaseParameter[]) => parameters.map(parameter => `DECLARE ${parameter.name} ${parameter.type} = NULL;`).join('\n')

export function executeScript(object:DatabaseObject, parameters:DatabaseParameter[]):string {
  const target = qualifiedName(object), args = argumentsOf(parameters)
  if (!args.length) return `EXEC ${target};\n`
  const list = args.map((parameter, index) => `    ${parameter.name} = ${parameter.name}${parameter.isOutput ? ' OUTPUT' : ''}${index < args.length - 1 ? ',' : ''}`).join('\n')
  return `${declarations(args)}\n\nEXEC ${target}\n${list};\n`
}

export function functionSelectScript(object:DatabaseObject, parameters:DatabaseParameter[]):string {
  const target = qualifiedName(object), args = argumentsOf(parameters)
  const call = `${target}(${args.map(parameter => parameter.name).join(', ')})`
  return `${args.length ? `${declarations(args)}\n\n` : ''}${object.type === 'tableFunction' ? `SELECT *\nFROM ${call};` : `SELECT ${call} AS [Result];`}\n`
}

export const newObjectLabel = (type:DatabaseObject['type']) => `New ${objectNames[type]}`

export function newObjectScript(type:DatabaseObject['type']):string {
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
