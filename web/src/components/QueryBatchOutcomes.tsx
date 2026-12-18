import { Fragment, useId, useState } from 'react'
import type { QueryBatchEvent } from '../api'

export default function QueryBatchOutcomes({ events, lineOffset }:{ events:QueryBatchEvent[], lineOffset:number }) {
  const id = useId()
  const [expanded, setExpanded] = useState<Record<string, boolean>>({})
  if (!events.length) return null
  const succeeded = events.filter(event => event.batch.succeeded).length
  const groups = new Map<string, { name:string, events:QueryBatchEvent[] }>()
  for (const event of events) {
    if (!groups.has(event.targetId)) groups.set(event.targetId, { name:event.targetName, events:[] })
    groups.get(event.targetId)!.events.push(event)
  }
  return <div className="query-batch-outcomes">
    <div className="query-batch-toolbar">
      <span><strong>{events.length} batch{events.length === 1 ? '' : 'es'}</strong> · <span className="query-result-ok">{succeeded} succeeded</span>{succeeded < events.length && <> · <span className="query-result-failed">{events.length - succeeded} failed</span></>}</span>
      <div>{[true, false].map(open => <button key={String(open)} type="button" className="query-tool" onClick={() => setExpanded(Object.fromEntries(events.map(event => [`${event.targetId}-${event.batch.batchNumber}`, open])))}>{open ? 'Expand all' : 'Collapse all'}</button>)}</div>
    </div>
    <div className="query-batch-scroll"><table aria-label="Batch outcomes">
      <thead><tr><th>Batch</th><th>SQL lines</th><th>Outcome</th><th>Duration</th><th>Output</th></tr></thead>
      {[...groups].map(([targetId, group]) => <tbody key={targetId}>
        <tr className="query-batch-connection"><th colSpan={5} scope="rowgroup">{group.name}<span>{group.events.length} batch{group.events.length === 1 ? '' : 'es'}</span></th></tr>
        {group.events.map(({ batch }) => {
          const key = `${targetId}-${batch.batchNumber}`
          const open = expanded[key] ?? !batch.succeeded
          const outputId = `${id}-${key}`
          const toggle = () => setExpanded(current => ({ ...current, [key]:!open }))
          return <Fragment key={key}>
            <tr className={`query-batch-row${open ? ' is-expanded' : ''}`} onClick={toggle}>
              <td><button type="button" className="query-batch-toggle" aria-label={`${group.name}, batch ${batch.batchNumber} output`} aria-expanded={open} aria-controls={outputId} onClick={event => { event.stopPropagation(); toggle() }}><span className="query-batch-chevron" aria-hidden="true">›</span>Batch {batch.batchNumber}</button></td>
              <td>{batch.startLine + lineOffset}–{batch.endLine + lineOffset}</td>
              <td className={batch.succeeded ? 'query-result-ok' : 'query-result-failed'}>{batch.succeeded ? 'Succeeded' : 'Failed'}</td>
              <td>{(batch.elapsedMilliseconds / 1000).toFixed(2)} s</td>
              <td className="query-batch-output-count">{batch.messages?.length ? `${batch.messages.length} message${batch.messages.length === 1 ? '' : 's'}` : batch.recordsAffected != null ? `${batch.recordsAffected.toLocaleString()} rows affected` : batch.succeeded ? 'No messages' : 'Error'}</td>
            </tr>
            <tr className="query-batch-details" hidden={!open}><td colSpan={5}>
              <div id={outputId} role="region" aria-label={`${group.name}, batch ${batch.batchNumber} output`}>
                {!!batch.messages?.length && <pre>{batch.messages.join('\n')}</pre>}
                {!batch.succeeded && <p className="query-result-failed">{batch.errorLine != null && <strong>Line {batch.errorLine + lineOffset}: </strong>}{batch.procedure && <strong>Procedure {batch.procedure}{batch.procedureLine != null && `, line ${batch.procedureLine}`}: </strong>}{batch.error ?? 'Execution failed; later batches were not run.'}</p>}
                {batch.recordsAffected != null && <p>{batch.recordsAffected.toLocaleString()} rows affected.</p>}
                {batch.succeeded && !batch.messages?.length && batch.recordsAffected == null && <p className="hint">Batch completed. No messages returned.</p>}
              </div>
            </td></tr>
          </Fragment>
        })}
      </tbody>)}
    </table></div>
  </div>
}
