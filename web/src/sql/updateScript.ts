import type { DatabaseColumn, DatabaseObject } from '../api'
import { qualifiedName, quoteIdentifier } from './completion'
import { generatedColumnReason, sqlLiteral, unscriptableTypeReason, type SkippedColumn } from './insertScript'
import type { ComparisonRow, QueryComparison } from './queryComparison'

export type UpdateStatementKind = 'insert' | 'update' | 'delete'
export type UpdateScript = { script:string, counts:Record<UpdateStatementKind, number>, skipped:SkippedColumn[], unscripted:number, error?:string }

type MappedColumn = { index:number, id:string, label:string, left:number | null, right:number | null, column?:DatabaseColumn, problem?:string }
type ScriptColumn = MappedColumn & { column:DatabaseColumn }

const sameName = (a:string, b:string) => a.toLocaleLowerCase() === b.toLocaleLowerCase()
const oneLine = (text:string) => text.replace(/[\r\n]+/g, ' ')

// Builds the statements that bring the baseline (the − side) in line with the compared connection (the + side):
// removed rows are deleted, changed rows updated by key, added rows inserted. It runs on the baseline, so the
// table's columns must come from the baseline connection. Identity values are inserted as they are, because
// the key that pairs the rows is usually the identity column and a new value would never match again.
export function buildUpdateScript(options:{ object:DatabaseObject, baselineName:string, comparedName:string, diff:QueryComparison, rows:ComparisonRow[], keyColumns:string[], tableColumns:DatabaseColumn[], include:Record<UpdateStatementKind, boolean> }):UpdateScript {
  const { object, diff, rows, keyColumns, tableColumns, include } = options
  const engine = object.engine ?? 'sqlserver'
  const id = (name:string) => quoteIdentifier(name, engine)
  const target = qualifiedName(object)
  const nothing:UpdateScript = { script:'', counts:{ insert:0, update:0, delete:0 }, skipped:[], unscripted:0 }
  if (!keyColumns.length) return { ...nothing, error:'Choose key columns to pair the rows before scripting updates.' }

  const used = new Set<string>()
  const mapped:MappedColumn[] = diff.columns.map((item, index) => {
    const base = { index, id:item.id, label:item.name || `Column ${index + 1}`, left:item.left, right:item.right }
    const column = tableColumns.find(c => c.name === item.name) ?? (engine === 'sqlserver' ? tableColumns.find(c => sameName(c.name, item.name)) : undefined)
    if (!column) return { ...base, problem:`not a column of ${object.schema}.${object.name}` }
    if (used.has(column.name)) return { ...base, column, problem:'duplicate column name' }
    used.add(column.name)
    return { ...base, column, problem:unscriptableTypeReason(column, engine) }
  })
  const keyed:ScriptColumn[] = []
  for (const id of keyColumns) {
    const key = mapped.find(item => item.id === id)
    if (!key?.column || key.problem) return { ...nothing, error:`Key column ${key?.label ?? id} cannot be used: ${key?.problem ?? 'it is not in the results'}.` }
    keyed.push(key as ScriptColumn)
  }
  const isKey = (item:MappedColumn) => keyColumns.includes(item.id)
  const scriptable = mapped.filter((item):item is ScriptColumn => !!item.column && !item.problem)
  // An identity column cannot be updated, a generated one cannot be written at all.
  const insertable = scriptable.filter(item => item.right !== null && (item.column.isIdentity || !generatedColumnReason(item.column, engine)))
  const updatable = scriptable.filter(item => item.left !== null && item.right !== null && !isKey(item) && !generatedColumnReason(item.column, engine))
  const skipped = mapped.filter(item => !isKey(item)).flatMap(item => {
    const reason = item.problem ?? (item.column?.isIdentity ? 'identity, inserted with its value but never updated' : item.column && generatedColumnReason(item.column, engine))
    return reason ? [{ name:item.column?.name ?? item.label, reason }] : []
  })

  const value = (row:unknown[], side:'left' | 'right', item:ScriptColumn) => sqlLiteral(row[item[side]!], item.column.type, engine)
  const where = (row:ComparisonRow) => keyed.map(key => {
    const text = value(row.left!, 'left', key)
    return `${id(key.column.name)}${text === 'NULL' ? ' IS NULL' : ` = ${text}`}`
  }).join(' AND ')

  const deletes = include.delete ? rows.filter(row => row.kind === 'removed').map(row => `DELETE FROM ${target} WHERE ${where(row)};`) : []
  let unscripted = 0
  const updates = include.update ? rows.filter(row => row.kind === 'changed').flatMap(row => {
    const changed = updatable.filter(item => row.changedColumns.includes(item.index))
    if (!changed.length) { unscripted++; return [] }
    return [`UPDATE ${target} SET ${changed.map(item => `${id(item.column.name)} = ${value(row.right!, 'right', item)}`).join(', ')} WHERE ${where(row)};`]
  }) : []
  const columnList = insertable.map(item => id(item.column.name)).join(', ')
  const identity = insertable.some(item => item.column.isIdentity)
  const override = engine === 'postgresql' && identity ? ' OVERRIDING SYSTEM VALUE' : ''
  const inserts = include.insert && insertable.length
    ? rows.filter(row => row.kind === 'added').map(row => `INSERT INTO ${target} (${columnList})${override} VALUES (${insertable.map(item => value(row.right!, 'right', item)).join(', ')});`) : []
  const counts = { insert:inserts.length, update:updates.length, delete:deletes.length }
  if (!inserts.length && !updates.length && !deletes.length) return { ...nothing, skipped, unscripted }

  const notes = [
    `-- Update script for ${oneLine(target)} on ${oneLine(options.baselineName)} (baseline): makes it match ${oneLine(options.comparedName)} (compared).`,
    `-- ${counts.delete} DELETE, ${counts.update} UPDATE and ${counts.insert} INSERT statements, rows paired by ${keyed.map(key => oneLine(id(key.column.name))).join(', ')}. The key must be unique in ${oneLine(target)}.`,
  ]
  if (skipped.length) notes.push(`-- Left out: ${skipped.map(item => `${oneLine(id(item.name))} (${oneLine(item.reason)})`).join(', ')}.`)
  if (unscripted) notes.push(`-- ${unscripted} changed row${unscripted === 1 ? ' differs' : 's differ'} only in columns that cannot be updated, so ${unscripted === 1 ? 'it is' : 'they are'} not scripted.`)
  const section = (title:string, statements:string[], wrap:string[] = []) => statements.length ? ['', `-- ${title} (${statements.length})`, ...wrap.slice(0, 1), ...statements, ...wrap.slice(1)] : []
  const script = [
    ...notes, '', ...(engine === 'sqlserver' ? ['SET XACT_ABORT ON;', 'BEGIN TRANSACTION;'] : ['START TRANSACTION;']),
    ...section('Delete rows only in the baseline', deletes),
    ...section('Update changed rows', updates),
    ...section('Insert rows only in the compared connection', inserts, engine === 'sqlserver' && identity ? [`SET IDENTITY_INSERT ${target} ON;`, `SET IDENTITY_INSERT ${target} OFF;`] : []),
    '', engine === 'sqlserver' ? 'COMMIT TRANSACTION;' : 'COMMIT;', '',
  ].join('\n')
  return { script, counts, skipped, unscripted }
}
