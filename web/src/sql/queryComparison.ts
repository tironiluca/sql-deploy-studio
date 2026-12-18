import type { QueryResult } from '../api'

export type ComparisonColumn = { id:string, name:string, left:number|null, right:number|null }
export type ComparisonRow = {
  kind:'added'|'removed'|'changed'|'unchanged', left?:unknown[], right?:unknown[],
  leftIndex?:number, rightIndex?:number, changedColumns:number[],
}
export type QueryComparison = {
  columns:ComparisonColumn[], rows:ComparisonRow[], schemaChanged:boolean, error?:string,
  counts:Record<ComparisonRow['kind'], number>,
}

// Include the occurrence so repeated (or unnamed) SELECT columns stay distinct.
export function comparisonColumns(left:string[], right:string[]):ComparisonColumn[] {
  function identify(names:string[]) {
    const occurrences = new Map<string, number>()
    return names.map(name => {
      const occurrence = (occurrences.get(name) ?? 0) + 1
      occurrences.set(name, occurrence)
      return { id:JSON.stringify([name, occurrence]), name }
    })
  }
  const columns:ComparisonColumn[] = identify(left).map((column, index) => ({ ...column, left:index, right:null }))
  const byId = new Map(columns.map(column => [column.id, column]))
  identify(right).forEach((column, index) => {
    const existing = byId.get(column.id)
    if (existing) existing.right = index
    else columns.push({ ...column, left:null, right:index })
  })
  return columns
}

// Compare typed values exactly. JSON objects are independent of property order;
// strings, numbers, NULL, empty strings, and absent columns remain different.
function canonical(value:unknown):unknown {
  if (value === null) return ['null']
  if (Array.isArray(value)) return ['array', value.map(canonical)]
  if (typeof value === 'object') return ['object', Object.entries(value).sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0).map(([key, item]) => [key, canonical(item)])]
  return [typeof value, value]
}
function signature(row:unknown[], columns:ComparisonColumn[], side:'left'|'right') {
  return JSON.stringify(columns.map(column => column[side] === null ? ['missing'] : canonical(row[column[side]!])))
}

export function compareQueryResults(left:Pick<QueryResult, 'columns'|'rows'>, right:Pick<QueryResult, 'columns'|'rows'>, keyColumns:string[] = []):QueryComparison {
  const columns = comparisonColumns(left.columns, right.columns)
  const comparison:QueryComparison = { columns, rows:[], schemaChanged:columns.some(column => column.left === null || column.right === null), counts:{ added:0, removed:0, changed:0, unchanged:0 } }
  const keys = keyColumns.map(id => columns.find(column => column.id === id))
  if (keys.some(column => !column || column.left === null || column.right === null)) {
    return { ...comparison, error:'A selected key column is missing from one of the results. Choose key columns present in both connections.' }
  }
  const matchingColumns = keyColumns.length ? keys as ComparisonColumn[] : columns
  const key = (row:unknown[], side:'left'|'right') => signature(row, matchingColumns, side)
  if (keyColumns.length) {
    for (const [side, result] of [['left', left], ['right', right]] as const) {
      const seen = new Set<string>()
      for (const row of result.rows) {
        const value = key(row, side)
        if (seen.has(value)) return { ...comparison, error:`${side === 'left' ? 'Baseline' : 'Compared connection'} contains duplicate values for the selected key columns. Choose columns that uniquely identify each row, or clear the keys to compare entire rows.` }
        seen.add(value)
      }
    }
  }
  const rightByKey = new Map<string, { indices:number[], used:number }>()
  right.rows.forEach((row, index) => {
    const value = key(row, 'right')
    let matches = rightByKey.get(value)
    if (!matches) { matches = { indices:[], used:0 }; rightByKey.set(value, matches) }
    matches.indices.push(index)
  })
  const consumed = new Set<number>()
  left.rows.forEach((row, leftIndex) => {
    const matches = rightByKey.get(key(row, 'left'))
    const rightIndex = matches?.indices[matches.used]
    if (rightIndex === undefined) comparison.rows.push({ kind:'removed', left:row, leftIndex, changedColumns:[] })
    else {
      matches!.used++; consumed.add(rightIndex)
      const other = right.rows[rightIndex]
      const changedColumns = columns.flatMap((column, index) => signature(row, [column], 'left') === signature(other, [column], 'right') ? [] : [index])
      comparison.rows.push({ kind:changedColumns.length ? 'changed' : 'unchanged', left:row, right:other, leftIndex, rightIndex, changedColumns })
    }
  })
  right.rows.forEach((row, rightIndex) => {
    if (!consumed.has(rightIndex)) comparison.rows.push({ kind:'added', right:row, rightIndex, changedColumns:[] })
  })
  for (const row of comparison.rows) comparison.counts[row.kind]++
  return comparison
}
