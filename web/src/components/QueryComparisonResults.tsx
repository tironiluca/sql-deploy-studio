import { useMemo, useRef, useState } from 'react'
import type { QueryTargetResult } from '../api'
import { compareQueryResults, type ComparisonRow } from '../sql/queryComparison'
import { cellText, downloadCsv } from '../sql/results'
import { connectionDescription } from './QueryConnectionExplorer'
import UpdateScriptDialog from './UpdateScriptDialog'

export type QueryComparisonOptions = { baseline:string, compared:string, keyColumns:string[], showUnchanged:boolean }
const PAGE_SIZE = 100

export default function QueryComparisonResults({ results, options, sql, onOpenScript, onChange }:{ results:QueryTargetResult[], options:QueryComparisonOptions, sql:string, onOpenScript:(script:string, targetId:string) => void, onChange:(patch:Partial<QueryComparisonOptions>) => void }) {
  const [filter, setFilter] = useState('')
  const [page, setPage] = useState(0)
  const [scriptOpen, setScriptOpen] = useState(false)
  const scriptTrigger = useRef<HTMLElement | null>(null)
  const succeeded = (result:QueryTargetResult) => !!result.result && !result.error && !result.result.error
  const baseline = results.find(result => result.targetId === options.baseline) ?? results.find(succeeded) ?? results[0]
  const compared = results.find(result => result.targetId === options.compared && result.targetId !== baseline?.targetId) ?? results.find(result => result.targetId !== baseline?.targetId && succeeded(result)) ?? results.find(result => result.targetId !== baseline?.targetId)
  const left = baseline?.result, right = compared?.result
  const failed = baseline?.error || compared?.error || left?.error || right?.error
  const diff = useMemo(() => left && right && !failed ? compareQueryResults(left, right, options.keyColumns) : undefined, [left, right, failed, options.keyColumns])
  const filtered = useMemo(() => {
    const search = filter.toLocaleLowerCase()
    return diff?.rows.filter(row => (options.showUnchanged || row.kind !== 'unchanged') && (!search || [...(row.left ?? []), ...(row.right ?? [])].some(value => (value === null ? 'NULL' : cellText(value)).toLocaleLowerCase().includes(search)))) ?? []
  }, [diff, filter, options.showUnchanged])
  const pages = Math.max(1, Math.ceil(filtered.length / PAGE_SIZE))
  const currentPage = Math.min(page, pages - 1)
  const visible = filtered.slice(currentPage * PAGE_SIZE, (currentPage + 1) * PAGE_SIZE)
  const complete = !left?.truncated && !right?.truncated
  function change(patch:Partial<QueryComparisonOptions>) { setPage(0); onChange(patch) }
  function closeScript() { setScriptOpen(false); scriptTrigger.current?.focus() }
  // Deleting rows because a capped result missed them would be wrong, so a script needs the whole comparison.
  const scriptBlocked = !diff || !!diff.error ? 'Compare two successful results first' : !options.keyColumns.length ? 'Choose key columns to script updates' : !complete ? 'The result limit was reached, so a script would be based on partial results. Narrow the SELECT to export one.' : ''
  function label(result:QueryTargetResult) { return connectionDescription({ ...result, id:result.targetId, name:result.targetName, tags:[], connectionStringMasked:'' }) }
  function exportDiff() {
    if (!diff || !baseline || !compared) return
    const rows:unknown[][] = []
    for (const row of filtered) {
      for (const side of row.kind === 'changed' ? ['left', 'right'] as const : [row.kind === 'removed' ? 'left' : 'right'] as const) {
        rows.push([row.kind, side === 'left' ? baseline.targetName : compared.targetName,
          row.leftIndex === undefined ? null : row.leftIndex + 1, row.rightIndex === undefined ? null : row.rightIndex + 1,
          ...diff.columns.map(column => column[side] === null ? '(column absent)' : row[side]?.[column[side]!])])
      }
    }
    downloadCsv(`${baseline.targetName}-vs-${compared.targetName}-diff.csv`, ['Change', 'Connection', 'Baseline row', 'Compared row', ...diff.columns.map(column => column.name)], rows)
  }
  function renderLine(row:ComparisonRow, index:number, side:'left'|'right') {
    const removed = side === 'left', unchanged = row.kind === 'unchanged'
    const status = unchanged ? 'Unchanged' : row.kind === 'changed' ? `Changed ${removed ? '−' : '+'}` : removed ? '− Removed' : '+ Added'
    return <tr key={`${index}-${side}`} className={unchanged ? '' : removed ? 'query-diff-removed' : 'query-diff-added'}>
      <td className="query-diff-row-number">{(removed || unchanged) && row.leftIndex !== undefined ? row.leftIndex + 1 : ''}</td>
      <td className="query-diff-row-number">{(!removed || unchanged) && row.rightIndex !== undefined ? row.rightIndex + 1 : ''}</td>
      <th scope="row">{status}</th>
      {diff!.columns.map((column, columnIndex) => {
        const absent = column[side] === null
        const value = absent ? '(column absent)' : row[side]?.[column[side]!]
        return <td key={column.id} className={row.changedColumns.includes(columnIndex) ? 'query-diff-changed-cell' : ''} tabIndex={0} title={value === null ? 'NULL' : cellText(value)}>
          {absent ? <span className="query-diff-null">(column absent)</span> : value === null ? <span className="query-diff-null">NULL</span> : cellText(value)}
        </td>
      })}
    </tr>
  }
  return <section className="query-comparison" aria-label="Query result comparison">
    {results.length < 2 ? <div className="query-results-empty"><h3>Compare query results</h3><p>Select at least two connections, then run the comparison. The same SELECT and parameter values run on every selected connection.</p></div> : <>
      <div className="query-diff-connections">
        <label>Baseline (−)<select className="select" value={baseline?.targetId ?? ''} onChange={event => change({ baseline:event.target.value, compared:event.target.value === compared?.targetId ? baseline?.targetId ?? '' : compared?.targetId ?? '' })}>{results.map(result => <option key={result.targetId} value={result.targetId}>{label(result)}</option>)}</select></label>
        <button type="button" className="query-tool" aria-label="Swap comparison connections" onClick={() => change({ baseline:compared!.targetId, compared:baseline!.targetId })}>⇄</button>
        <label>Compared connection (+)<select className="select" value={compared?.targetId ?? ''} onChange={event => change({ baseline:baseline!.targetId, compared:event.target.value })}>{results.filter(result => result.targetId !== baseline?.targetId).map(result => <option key={result.targetId} value={result.targetId}>{label(result)}</option>)}</select></label>
      </div>
      {results.some(result => result.error || result.result?.error) && <p className="query-inline-error" role="alert">{results.filter(result => result.error || result.result?.error).map(result => `${result.targetName}: ${result.error || result.result?.error}`).join('\n')}</p>}
      {!left || !right || failed ? <div className="query-grid-empty">Both connections must return successful results before they can be compared. Choose another connection or fix the query and run it again.</div> : <>
        <div className="query-grid-toolbar query-diff-toolbar">
          <details className="query-diff-keys"><summary>Key columns ({options.keyColumns.length || 'none'})</summary><div className="query-diff-key-picker" role="group" aria-label="Comparison key columns">
            <p>Choose columns that uniquely identify each row.</p>
            {diff?.columns.map((column, index) => <label key={column.id}><input type="checkbox" checked={options.keyColumns.includes(column.id)} disabled={column.left === null || column.right === null} onChange={event => change({ keyColumns:event.target.checked ? [...options.keyColumns, column.id] : options.keyColumns.filter(id => id !== column.id) })} />{column.name || `(unnamed column ${index + 1})`}{diff.columns.filter(other => other.name === column.name).length > 1 ? ` [${index + 1}]` : ''}</label>)}
            <button type="button" className="query-tool" onClick={() => change({ keyColumns:[] })}>Compare entire rows</button>
          </div></details>
          <label className="query-check"><input type="checkbox" checked={options.showUnchanged} onChange={event => change({ showUnchanged:event.target.checked })} />Show unchanged</label>
          <label className="query-filter"><span>Filter differences</span><input className="input" type="search" placeholder="Filter differences…" value={filter} onChange={event => { setFilter(event.target.value); setPage(0) }} /></label>
          <button type="button" className="query-tool" disabled={!diff || !!diff.error} onClick={exportDiff}>Export diff CSV</button>
          <button type="button" className="query-tool" disabled={!!scriptBlocked} title={scriptBlocked || `Script the filtered differences as DELETE, UPDATE and INSERT statements that bring ${baseline!.targetName} (−) in line with ${compared!.targetName} (+)`} onClick={e => { scriptTrigger.current = e.currentTarget; setScriptOpen(true) }}>Export update script</button>
        </div>
        <p className="query-diff-hint">{options.keyColumns.length ? 'Rows match by the selected keys. Changed cells are highlighted in the − / + row pair.' : 'Row order is ignored. Choose key columns to pair changed records; otherwise different rows appear as removed and added.'}</p>
        {!complete && <p className="query-truncation" role="status">Partial comparison: {left.truncated ? `${baseline!.targetName} (${left.rows.length} rows)` : ''}{left.truncated && right.truncated ? ' and ' : ''}{right.truncated ? `${compared!.targetName} (${right.rows.length} rows)` : ''} reached the result limit. Differences apply only to captured rows; narrow the SELECT to compare all data.</p>}
        {diff?.schemaChanged && <p className="query-truncation">Columns differ: {diff.columns.filter(column => column.left === null || column.right === null).map(column => `${column.left === null ? '+' : '−'} ${column.name || '(unnamed)'}`).join(', ')}. Absent columns are distinct from NULL.</p>}
        {diff?.error ? <p className="query-inline-error" role="alert">{diff.error}</p> : diff && <>
          <div className="query-diff-summary" role="status" aria-label="Difference summary"><span className="query-result-ok">+ {diff.counts.added} added</span><span className="query-result-failed">− {diff.counts.removed} removed</span><span>{diff.counts.changed} changed</span><span>{diff.counts.unchanged} unchanged</span><span>{complete ? 'Captured results' : 'Partial results'}</span></div>
          <div className="query-grid-scroll" tabIndex={0} role="region" aria-label="Result differences">
            <table className="query-diff-table" aria-label={`Result differences: ${baseline!.targetName} vs ${compared!.targetName}`}>
              <thead><tr><th scope="col" title={baseline!.targetName}>− Row</th><th scope="col" title={compared!.targetName}>+ Row</th><th scope="col">Change</th>{diff.columns.map(column => <th scope="col" key={column.id}>{column.left === null ? '+ ' : column.right === null ? '− ' : ''}{column.name || '(unnamed)'}</th>)}</tr></thead>
              <tbody>{visible.flatMap((row, index) => row.kind === 'changed' ? [renderLine(row, index, 'left'), renderLine(row, index, 'right')] : [renderLine(row, index, row.kind === 'removed' ? 'left' : 'right')])}</tbody>
            </table>
            {!filtered.length && <div className="query-grid-empty">{filter ? 'No differences match this filter.' : diff.counts.added + diff.counts.removed + diff.counts.changed === 0 && !diff.schemaChanged ? complete ? 'Captured results are identical.' : 'Captured rows match. Full results may differ because the result limit was reached.' : 'No rows to display.'}</div>}
          </div>
          <div className="query-grid-footer"><span>{filtered.length} / {diff.rows.length} records shown</span><div className="query-pagination"><button type="button" className="query-tool" disabled={currentPage === 0} onClick={() => setPage(currentPage - 1)}>Previous</button><span>Page {currentPage + 1} of {pages}</span><button type="button" className="query-tool" disabled={currentPage + 1 >= pages} onClick={() => setPage(currentPage + 1)}>Next</button></div></div>
        </>}
      </>}
    </>}
    {scriptOpen && diff && baseline && compared && <UpdateScriptDialog baselineId={baseline.targetId} baselineName={baseline.targetName} comparedName={compared.targetName} sql={sql} diff={diff} rows={filtered} keyColumns={options.keyColumns} onOpenQuery={script => { setScriptOpen(false); onOpenScript(script, baseline.targetId) }} onClose={closeScript} />}
  </section>
}
