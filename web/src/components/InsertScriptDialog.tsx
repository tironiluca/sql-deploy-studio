import { useEffect, useMemo, useRef, useState } from 'react'
import { buildInsertScript } from '../sql/insertScript'
import { downloadSql } from '../sql/results'
import { useSourceTable } from '../useSourceTable'
import SourceTableSelect from './SourceTableSelect'

type Props = { targetId:string, targetName:string, sql:string, columns:string[], rows:unknown[][], truncated:boolean, onClose:() => void }

export default function InsertScriptDialog({ targetId, targetName, sql, columns, rows, truncated, onClose }:Props) {
  const { objects, choice, setChoice, object, tableColumns, error } = useSourceTable(targetId, sql)
  const [notice, setNotice] = useState('')
  const select = useRef<HTMLSelectElement>(null)

  useEffect(() => { select.current?.focus() }, [objects])
  useEffect(() => setNotice(''), [object])
  useEffect(() => {
    function onKey(e:KeyboardEvent) { if (e.key === 'Escape') onClose() }
    document.addEventListener('keydown', onKey)
    return () => document.removeEventListener('keydown', onKey)
  }, [onClose])

  const built = useMemo(() => object && tableColumns ? buildInsertScript({ object, targetName, resultColumns:columns, rows, tableColumns, truncated }) : undefined, [object, tableColumns, targetName, columns, rows, truncated])
  const fileName = `${targetName}-${object?.name ?? 'table'}-insert.sql`

  async function copy() {
    if (!built?.script) return
    try { await navigator.clipboard.writeText(built.script); setNotice('Copied to clipboard.') }
    catch { setNotice('Clipboard access failed. Use Download .sql instead.') }
  }

  return <div className="json-preview-overlay" onMouseDown={e => { if (e.target === e.currentTarget) onClose() }}>
    <div className="json-preview-dialog" role="dialog" aria-modal="true" aria-label={`Export as INSERT — ${targetName}`}>
      <div className="json-preview-header">
        <h3>Export as INSERT · {targetName}</h3>
        <button type="button" className="query-tool" onClick={onClose} aria-label="Close INSERT export">✕</button>
      </div>
      <div className="json-preview-toolbar">
        <SourceTableSelect ref={select} objects={objects} choice={choice} placeholder="Choose the source table…" onChange={setChoice} />
        <button type="button" className="query-tool" disabled={!built?.script} onClick={() => void copy()}>Copy</button>
        <button type="button" className="query-tool" disabled={!built?.script} onClick={() => { downloadSql(fileName, built!.script); setNotice(`Saved ${built!.rowCount} INSERT${built!.rowCount === 1 ? '' : 's'}.`) }}>Download .sql</button>
        <span role="status" className="json-preview-notice">{notice}</span>
      </div>
      {error && <p className="query-inline-error" role="alert">{error}</p>}
      {!error && object && !tableColumns && <p className="insert-script-note" role="status">Reading columns of {object.schema}.{object.name}…</p>}
      {!error && !object && objects && <p className="insert-script-note">Choose the table these rows were selected from. Identity, computed and rowversion columns are left out so the database generates them.</p>}
      {built && built.skipped.length > 0 && <p className="insert-script-note" role="status">Left out: {built.skipped.map(s => `${s.name} (${s.reason})`).join(', ')}.</p>}
      {built && !built.script && <p className="query-inline-error" role="alert">Nothing to insert: none of the returned columns can be written to {object?.schema}.{object?.name}.</p>}
      <textarea className="json-preview-text" readOnly spellCheck={false} aria-label="INSERT script" value={built?.script ?? ''} />
    </div>
  </div>
}
