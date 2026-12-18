import type { DatabaseColumn } from '../api'

// `meta` is opaque to the input; the page uses it to carry the owning schema of a table suggestion.
export type Suggestion = { value:string, detail?:string, meta?:string }

const same = (a:string, b:string) => a.toLocaleLowerCase() === b.toLocaleLowerCase()

export const splitList = (value:string) => value.split(',').map(item => item.trim()).filter(Boolean)

// In a comma separated list the word being typed is whatever follows the last comma.
export function activeToken(value:string, multi:boolean) {
  if (!multi) return { head:'', token:value }
  const comma = value.lastIndexOf(',')
  return { head:value.slice(0, comma + 1), token:value.slice(comma + 1) }
}

export function pickSuggestion(value:string, picked:string, multi:boolean) {
  if (!multi) return picked
  const { head } = activeToken(value, true)
  return `${head ? `${head.trimEnd()} ` : ''}${picked}, `
}

// Prefix matches first, then substring matches; already chosen words are not offered again.
export function filterSuggestions(items:Suggestion[], query:string, taken:string[] = [], limit = 100) {
  const needle = query.trim().toLocaleLowerCase()
  const candidates = items.filter(item => !taken.some(name => same(name, item.value)))
  const starts = candidates.filter(item => item.value.toLocaleLowerCase().startsWith(needle))
  const rest = needle ? candidates.filter(item => !starts.includes(item) && item.value.toLocaleLowerCase().includes(needle)) : []
  const matches = [...starts, ...rest]
  // A lone suggestion identical to what is typed adds nothing; a different casing is still worth offering.
  if (matches.length === 1 && matches[0].value === query.trim()) return []
  return matches.slice(0, limit)
}

export type CatalogTable = { schema:string, name:string, columnCount?:number }
export const findTable = (tables:CatalogTable[], schema:string, table:string) =>
  tables.find(item => same(item.schema, schema.trim()) && same(item.name, table.trim()))

export function schemaSuggestions(tables:CatalogTable[]):Suggestion[] {
  const counts = new Map<string, number>()
  for (const { schema } of tables) counts.set(schema, (counts.get(schema) ?? 0) + 1)
  return [...counts].map(([schema, count]) => ({ value:schema, detail:`${count} table${count === 1 ? '' : 's'}` }))
}

// A known schema narrows the list to its tables; otherwise every table is offered with its schema attached.
export function tableSuggestions(tables:CatalogTable[], schema:string):Suggestion[] {
  const scoped = tables.some(item => same(item.schema, schema.trim()))
  return tables.filter(item => !scoped || same(item.schema, schema.trim()))
    .map(item => ({ value:item.name, meta:item.schema, detail:scoped ? (item.columnCount === undefined ? undefined : `${item.columnCount} columns`) : item.schema }))
}

// The server skips computed, generated and rowversion columns and rejects them as keys, so never offer them.
const comparable = (column:DatabaseColumn) => !column.isComputed && !column.isGeneratedAlways && !/^(timestamp|rowversion)$/i.test(column.type)

// Keys cannot also be ignored, so each list leaves out the columns already chosen in the other.
export function columnSuggestions(columns:DatabaseColumn[], otherList:string):Suggestion[] {
  const excluded = splitList(otherList)
  return columns.filter(column => comparable(column) && !excluded.some(name => same(name, column.name)))
    .map(column => ({ value:column.name, detail:[column.type, column.isIdentity && 'identity', column.isNullable && 'nullable'].filter(Boolean).join(' · ') }))
}
