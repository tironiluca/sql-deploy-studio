import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import type { SchemaCompareOptions, SchemaObject } from '../../api'
import { renderSql } from '../../sql/highlight'
import { sideBySideDiff, type Segment } from '../../sql/schemaCompare'
import { actionLabel, statusLabel, type ObjectAction } from './model'
import { Icon } from './primitives'

function renderLine(segments: Segment[] | undefined, text: string | undefined, highlightEnabled: boolean) {
  if (!segments) return renderSql(text || '', highlightEnabled)
  return segments.map((segment, index) => segment.changed
    ? <mark className="diff-chunk" key={index}>{renderSql(segment.text, highlightEnabled)}</mark>
    : <span key={index}>{renderSql(segment.text, highlightEnabled)}</span>)
}

type Props = {
  object: SchemaObject
  action: ObjectAction
  sourceLabel: string
  destinationLabel: string
  options: SchemaCompareOptions
  highlight: boolean
  /** Notices about the selected object (constraint names, column order), shown above the code. */
  children?: ReactNode
  /** Column order is a difference, so the columns are shown in each side's own order instead of lined up. */
  showColumnOrder?: boolean
}

/** Side-by-side definition diff with Visual Studio style previous/next difference navigation. */
export default function DiffPane({ object, action, sourceLabel, destinationLabel, options, highlight, children, showColumnOrder }: Props) {
  const sourceRef = useRef<HTMLDivElement>(null)
  const destinationRef = useRef<HTMLDivElement>(null)
  const syncing = useRef(false)
  const [current, setCurrent] = useState(-1)
  const diff = useMemo(() => sideBySideDiff(object.sourceDefinition, object.destinationDefinition, options, showColumnOrder ? undefined : object.columnOrderMismatch ?? undefined), [object, options, showColumnOrder])
  const rowChanged = (row: (typeof diff)[number]) => row.kind === 'changed' || !!row.sourceChanged || !!row.destinationChanged
  const hunks = useMemo(() => diff.flatMap((row, index) => rowChanged(row) && (index === 0 || !rowChanged(diff[index - 1])) ? [index] : []), [diff])
  const removed = diff.filter(row => row.source && (row.sourceChanged ?? row.kind === 'changed')).length
  const added = diff.filter(row => row.destination && (row.destinationChanged ?? row.kind === 'changed')).length

  function reveal(index: number, align: 'center' | 'start') {
    const pane = sourceRef.current; const row = pane?.querySelector<HTMLElement>(`[data-row="${index}"]`)
    if (!pane || !row) return
    pane.scrollTop = Math.max(0, align === 'center' ? row.offsetTop - pane.clientHeight / 2 + row.offsetHeight / 2 : row.offsetTop - row.offsetHeight * 3)
  }
  // Open every object at its first difference rather than at the top of a long definition.
  useEffect(() => { setCurrent(-1); if (hunks.length) reveal(hunks[0], 'start'); else if (sourceRef.current) { sourceRef.current.scrollTop = 0; if (destinationRef.current) destinationRef.current.scrollTop = 0 } }, [object.key, hunks])
  function step(direction: 1 | -1) {
    if (!hunks.length) return
    const next = current < 0 ? (direction === 1 ? 0 : hunks.length - 1) : (current + direction + hunks.length) % hunks.length
    setCurrent(next); reveal(hunks[next], 'center')
  }
  function sync(from: 'source' | 'destination') {
    if (syncing.current) return
    const pane = from === 'source' ? sourceRef.current : destinationRef.current
    const other = from === 'source' ? destinationRef.current : sourceRef.current
    if (!pane || !other) return
    syncing.current = true
    other.scrollTop = pane.scrollTop; other.scrollLeft = pane.scrollLeft
    requestAnimationFrame(() => { syncing.current = false })
  }

  return <section className="schema-diff-panel" aria-label="Definition diff">
    <div className="schema-diff-heading">
      <h3>{object.schema}.{object.name}</h3>
      <span className="badge">{object.type}</span>
      <span className={`schema-diff-status status-${object.status}`}>{statusLabel[object.status]}{action !== 'None' && <> · {actionLabel[action]}</>}</span>
      <span className="schema-diff-spacer" />
      {(removed > 0 || added > 0) && <span className="schema-diff-stats" title={`${removed} line${removed === 1 ? '' : 's'} differ on the source, ${added} on the destination`}><b className="del">−{removed}</b><b className="add">+{added}</b></span>}
      <span className="schema-diff-nav" role="group" aria-label="Navigate differences">
        <button type="button" className="schema-icon-button" onClick={() => step(-1)} disabled={!hunks.length} aria-label="Previous difference" title="Previous difference"><Icon name="up" /></button>
        <span aria-live="polite">{hunks.length ? (current < 0 ? plural(hunks.length) : `${current + 1} of ${hunks.length}`) : 'No differences'}</span>
        <button type="button" className="schema-icon-button" onClick={() => step(1)} disabled={!hunks.length} aria-label="Next difference" title="Next difference"><Icon name="down" /></button>
      </span>
    </div>
    {children}
    <div className="schema-diff-column-headings"><span>Source: {sourceLabel}</span><span>Destination: {destinationLabel}</span></div>
    <div className="schema-side-by-side" role="region" aria-label={`Side-by-side diff for ${object.schema}.${object.name}`}>
      <div ref={sourceRef} className="schema-code-pane source-pane" onScroll={() => sync('source')}>{diff.map((row, index) => <div data-row={index} className={`side-line ${row.source ? ((row.sourceChanged ?? row.kind === 'changed') ? 'removed' : 'same') : 'empty'}`} key={index}><span>{row.source?.sourceLine || ''}</span><code>{renderLine(row.sourceSegments, row.source?.text, highlight)}</code></div>)}</div>
      <div ref={destinationRef} className="schema-code-pane destination-pane" onScroll={() => sync('destination')}>{diff.map((row, index) => <div className={`side-line ${row.destination ? ((row.destinationChanged ?? row.kind === 'changed') ? 'added' : 'same') : 'empty'}`} key={index}><span>{row.destination?.destinationLine || ''}</span><code>{renderLine(row.destinationSegments, row.destination?.text, highlight)}</code></div>)}</div>
    </div>
  </section>
}

const plural = (count: number) => `${count} difference${count === 1 ? '' : 's'}`
