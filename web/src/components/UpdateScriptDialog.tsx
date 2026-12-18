import { useEffect, useMemo, useRef, useState } from 'react'
import type { ComparisonRow, QueryComparison } from '../sql/queryComparison'
import { downloadSql } from '../sql/results'
import { buildUpdateScript, type UpdateStatementKind } from '../sql/updateScript'
import { useSourceTable } from '../useSourceTable'
import SourceTableSelect from './SourceTableSelect'

type Props = { baselineId:string, baselineName:string, comparedName:string, sql:string, diff:QueryComparison, rows:ComparisonRow[], keyColumns:string[], onOpenQuery:(script:string) => void, onClose:() => void }

const kinds:{ kind:UpdateStatementKind, row:ComparisonRow['kind'], label:string }[] = [
  { kind:'delete', row:'removed', label:'DELETE removed' },
  { kind:'update', row:'changed', label:'UPDATE changed' },
  { kind:'insert', row:'added', label:'INSERT added' },
]

export default function UpdateScriptDialog({ baselineId, baselineName, comparedName, sql, diff, rows, keyColumns, onOpenQuery, onClose }:Props) {
  // The script runs on the baseline, so the table and its columns are read from that connection.
  const { objects, choice, setChoice, object, tableColumns, error } = useSourceTable(baselineId, sql)
  const [include, setInclude] = useState<Record<UpdateStatementKind, boolean>>({ insert:true, update:true, delete:true })
  const [notice, setNotice] = useState('')
  const select = useRef<HTMLSelectElement>(null)
  const available = (row:ComparisonRow['kind']) => rows.filter(item => item.kind === row).length

  useEffect(() => { select.current?.focus() }, [objects])
  useEffect(() => setNotice(''), [object, include])
  useEffect(() => {
    function onKey(e:KeyboardEvent) { if (e.key === 'Escape') onClose() }
    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [onClose])

  const built = useMemo(() => object && tableColumns ? buildUpdateScript({ object, baselineName, comparedName, diff, rows, keyColumns, tableColumns, include }) : undefined, [object, tableColumns, baselineName, comparedName, diff, rows, keyColumns, include])
  const statements = built ? built.counts.insert + built.counts.update + built.counts.delete : 0
  const fileName = `${baselineName}-${object?.name ?? 'table'}-update.sql`

  async function copy() {
    if (!built?.script) return
    try { await navigator.clipboard.writeText(built.script); setNotice('Copied to clipboard.') }
    catch { setNotice('Clipboard access failed. Use Download .sql instead.') }
  }

  return <div className="json-preview-overlay" onMouseDown={e => { if (e.target === e.currentTarget) onClose() }}>
    <div className="json-preview-dialog" role="dialog" aria-modal="true" aria-label={`Export update script — ${baselineName}`}>
      <div className="json-preview-header">
        <h3>Update script for {baselineName} · matches {comparedName}</h3>
        <button type="button" className="query-tool" onClick={onClose} aria-label="Close update script export">✕</button>
      </div>
      <div className="json-preview-toolbar">
        <SourceTableSelect ref={select} objects={objects} choice={choice} placeholder="Choose the source table…" onChange={setChoice} />
        {kinds.map(({ kind, row, label }) => <label key={kind} className="query-check"><input type="checkbox" checked={include[kind] && available(row) > 0} disabled={!available(row)} onChange={e => setInclude(current => ({ ...current, [kind]:e.target.checked }))} />{label} ({available(row)})</label>)}
        <button type="button" className="query-tool" disabled={!built?.script} onClick={() => void copy()}>Copy</button>
        <button type="button" className="query-tool" disabled={!built?.script} onClick={() => { downloadSql(fileName, built!.script); setNotice(`Saved ${statements} statement${statements === 1 ? '' : 's'}.`) }}>Download .sql</button>
        <button type="button" className="query-tool" disabled={!built?.script} title={`Open this script in a new Query tab that runs on ${baselineName}, for review and execution`} onClick={() => onOpenQuery(built!.script)}>Open in Query Tab</button>
        <span role="status" className="json-preview-notice">{notice}</span>
      </div>
      {error && <p className="query-inline-error" role="alert">{error}</p>}
      {!error && object && !tableColumns && <p className="insert-script-note" role="status">Reading columns of {object.schema}.{object.name} on {baselineName}…</p>}
      {!error && !object && objects && <p className="insert-script-note">Choose the table these rows were selected from. The script changes {baselineName} (−) so that it matches {comparedName} (+), pairing rows by the key columns. Identity values are inserted as they are; computed and rowversion columns are left out. Only the filtered differences are scripted.</p>}
      {built?.error && <p className="query-inline-error" role="alert">{built.error}</p>}
      {built && built.skipped.length > 0 && <p className="insert-script-note" role="status">Left out: {built.skipped.map(s => `${s.name} (${s.reason})`).join(', ')}.</p>}
      {built && built.unscripted > 0 && <p className="insert-script-note" role="status">{built.unscripted} changed row{built.unscripted === 1 ? '' : 's'} differ only in columns that cannot be updated and {built.unscripted === 1 ? 'is' : 'are'} not scripted.</p>}
      {built && !built.script && !built.error && <p className="insert-script-note" role="status">Nothing to script: the selected statement types match no difference that can be written to {object?.schema}.{object?.name}.</p>}
      <textarea className="json-preview-text" readOnly spellCheck={false} aria-label="Update script" value={built?.script ?? ''} />
    </div>
  </div>
}
