import { Fragment, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent, type ReactNode } from 'react'
import type { QueryResult } from '../api'
import ContextMenu, { type ContextMenuItem, type ContextMenuState } from './ContextMenu'
import InsertScriptDialog from './InsertScriptDialog'
import JsonPreviewDialog from './JsonPreviewDialog'
import { looksLikeJson } from '../sql/json'
import { cellText, compareCells, delimitedText, downloadCsv } from '../sql/results'

type Cell = { row:number, column:number }
const ROW_HEIGHT = 30
const OVERSCAN = 8
export default function QueryResultsGrid({ result, targetId, targetName, sql, footerAction }:{ result:QueryResult, targetId:string, targetName:string, sql:string, footerAction?:ReactNode }) {
  const [filters, setFilters] = useState<Record<number, string>>({})
  const [sort, setSort] = useState<{ column:number, direction:1|-1 }>()
  const [scrollTop, setScrollTop] = useState(0)
  const [viewportHeight, setViewportHeight] = useState(360)
  const [anchor, setAnchor] = useState<Cell>({ row:0, column:0 })
  const [active, setActive] = useState<Cell>({ row:0, column:0 })
  const [widths, setWidths] = useState<Record<number, number>>({})
  const [includeHeaders, setIncludeHeaders] = useState(true)
  const [notice, setNotice] = useState('')
  const [jsonPreview, setJsonPreview] = useState<{ label:string, value:string }>()
  const [insertRows, setInsertRows] = useState<unknown[][]>()
  const [menu, setMenu] = useState<ContextMenuState>()
  const scroll = useRef<HTMLDivElement>(null)
  const table = useRef<HTMLTableElement>(null)
  const filterInputs = useRef<Array<HTMLInputElement | null>>([])
  const menuTrigger = useRef<HTMLElement | null>(null)
  const pendingFocus = useRef<Cell>()
  const resize = useRef<{ column:number, x:number, width:number }>()
  const jsonTrigger = useRef<HTMLElement | null>(null)
  const insertTrigger = useRef<HTMLElement | null>(null)
  const columnNames = useMemo(() => {
    const counts = new Map<string, number>()
    for (const name of result.columns) counts.set(name, (counts.get(name) ?? 0) + 1)
    return result.columns.map((name, column) => {
      if (!name) return `Column ${column + 1}`
      return counts.get(name)! > 1 ? `${name} (column ${column + 1})` : name
    })
  }, [result.columns])
  const hasFilters = Object.values(filters).some(Boolean)
  const filtered = useMemo(() => {
    const conditions = Object.entries(filters).filter(([, value]) => value !== '')
      .map(([column, value]) => ({ column:Number(column), text:value.toLocaleLowerCase() }))
    const rows = result.rows.map((values, index) => ({ values, index }))
      .filter(({ values }) => conditions.every(({ column, text }) =>
        (values[column] == null ? 'NULL' : cellText(values[column])).toLocaleLowerCase().includes(text)))
    if (sort) rows.sort((a, b) => compareCells(a.values[sort.column], b.values[sort.column]) * sort.direction || a.index - b.index)
    return rows
  }, [result, filters, sort])
  const firstRow = Math.max(0, Math.min(filtered.length, Math.floor(scrollTop / ROW_HEIGHT)) - OVERSCAN)
  const lastRow = Math.min(filtered.length, Math.ceil((scrollTop + viewportHeight) / ROW_HEIGHT) + OVERSCAN)
  const renderedRows = Array.from({ length:Math.max(0, lastRow - firstRow) }, (_, index) => firstRow + index)
  // Keep the roving tab stop mounted even when scrolling away from the focused cell.
  if (active.row < filtered.length && active.row < firstRow) renderedRows.unshift(active.row)
  if (active.row < filtered.length && active.row >= lastRow) renderedRows.push(active.row)
  const top = Math.min(anchor.row, active.row), bottom = Math.max(anchor.row, active.row)
  const left = Math.min(anchor.column, active.column), right = Math.max(anchor.column, active.column)
  const selected = Math.max(0, Math.min(bottom, filtered.length - 1) - top + 1) * Math.max(0, Math.min(right, result.columns.length - 1) - left + 1)

  useLayoutEffect(() => {
    const element = scroll.current!
    const measure = () => { setViewportHeight(element.clientHeight); setScrollTop(element.scrollTop) }
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(element)
    return () => observer.disconnect()
  }, [])
  useLayoutEffect(() => {
    const cell = pendingFocus.current
    if (!cell) return
    pendingFocus.current = undefined
    const element = table.current?.querySelector<HTMLElement>(`[data-row="${cell.row}"][data-column="${cell.column}"]`)
    if (!element || !scroll.current) return
    element.focus({ preventScroll:true })
    const bounds = element.getBoundingClientRect(), viewport = scroll.current.getBoundingClientRect()
    const leftEdge = viewport.left + (table.current?.tHead?.rows[0].cells[0].offsetWidth ?? 0)
    if (bounds.left < leftEdge) scroll.current.scrollLeft += bounds.left - leftEdge
    else if (bounds.right > viewport.left + scroll.current.clientWidth) scroll.current.scrollLeft += Math.min(bounds.left - leftEdge, bounds.right - viewport.left - scroll.current.clientWidth)
  }, [active])

  function columnLabel(column:number) { return result.columns[column] || `Column ${column + 1}` }
  function openJson(label:string, value:string, trigger?:HTMLElement) {
    jsonTrigger.current = trigger ?? (document.activeElement as HTMLElement | null)
    setJsonPreview({ label, value })
  }
  function closeJson() { setJsonPreview(undefined); jsonTrigger.current?.focus() }
  function closeInsert() { setInsertRows(undefined); insertTrigger.current?.focus() }
  function resetSelection() {
    if (scroll.current) scroll.current.scrollTop = 0
    setScrollTop(0); setAnchor({ row:0, column:0 }); setActive({ row:0, column:0 }); setNotice('')
  }
  function changeSort(column:number, direction?:1|-1) {
    setSort(direction ? { column, direction } : undefined)
    resetSelection()
  }
  function changeFilter(column:number, value:string) {
    setFilters(current => ({ ...current, [column]:value }))
    resetSelection()
  }
  function clearFilters() { setFilters({}); resetSelection() }
  function select(cell:Cell, extend = false) {
    const element = scroll.current
    if (element) {
      const rowTop = cell.row * ROW_HEIGHT
      const headerHeight = table.current?.tHead?.offsetHeight ?? ROW_HEIGHT
      if (rowTop < element.scrollTop) element.scrollTop = rowTop
      else if (rowTop + ROW_HEIGHT + headerHeight > element.scrollTop + element.clientHeight) {
        element.scrollTop = rowTop + ROW_HEIGHT + headerHeight - element.clientHeight
      }
      setScrollTop(element.scrollTop)
    }
    pendingFocus.current = cell
    if (!extend) setAnchor(cell)
    setActive(cell)
  }
  async function copy(cell?:Cell) {
    const rows = cell ? [[filtered[cell.row]?.values[cell.column]]] : filtered.slice(top, bottom + 1).map(row => row.values.slice(left, right + 1))
    if (!rows.length) return
    const count = cell ? 1 : selected
    if (includeHeaders && count > 1) rows.unshift(result.columns.slice(left, right + 1))
    try { await navigator.clipboard.writeText(delimitedText(rows, '\t')); setNotice(`Copied ${count} cell${count === 1 ? '' : 's'}.`) }
    catch { setNotice('Clipboard access failed. Use Export CSV to save the rows.') }
  }
  function closeMenu(restoreFocus?:boolean) {
    setMenu(undefined)
    if (restoreFocus) menuTrigger.current?.focus({ preventScroll:true })
  }
  function openMenu(event:MouseEvent<HTMLElement> | KeyboardEvent<HTMLElement>, column:number, row?:number) {
    event.preventDefault()
    const trigger = event.currentTarget.matches('th')
      ? (event.target as HTMLElement).closest<HTMLElement>('button, input, [tabindex]') ?? event.currentTarget.querySelector<HTMLElement>('.query-column-menu')!
      : event.currentTarget
    const bounds = trigger.getBoundingClientRect()
    const atPointer = event.type === 'contextmenu' && 'clientX' in event && (event.clientX || event.clientY)
    menuTrigger.current = trigger
    const items:ContextMenuItem[] = [
      { label:'Sort ascending', onSelect:() => changeSort(column, 1) },
      { label:'Sort descending', onSelect:() => changeSort(column, -1) },
    ]
    if (sort) items.push({ label:'Clear sort', onSelect:() => changeSort(sort.column) })
    items.push({ label:'Filter column…', separatorBefore:true, onSelect:() => {
      filterInputs.current[column]?.focus()
      filterInputs.current[column]?.select()
    } })
    if (filters[column]) items.push({ label:'Clear column filter', onSelect:() => changeFilter(column, '') })
    if (hasFilters) items.push({ label:'Clear all filters', onSelect:clearFilters })
    if (row !== undefined) {
      items.push({ label:'Copy cell', separatorBefore:true, onSelect:() => void copy({ row, column }) })
      if (selected > 1) items.push({ label:'Copy selection', onSelect:() => void copy() })
      const value = filtered[row]?.values[column]
      if (looksLikeJson(value)) items.push({ label:'View JSON', onSelect:() => openJson(`${columnLabel(column)} · row ${row + 1}`, value, trigger) })
    }
    setMenu({ x:atPointer ? event.clientX : bounds.left, y:atPointer ? event.clientY : bounds.bottom, label:`Actions for ${columnNames[column]}`, items, anchor:trigger })
  }
  function handleKey(event:KeyboardEvent<HTMLTableCellElement>, row:number, column:number) {
    if (event.target !== event.currentTarget) return
    if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) { openMenu(event, column, row); return }
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'c') { event.preventDefault(); void copy(); return }
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'a') {
      event.preventDefault(); setAnchor({ row:0, column:0 }); select({ row:filtered.length - 1, column:result.columns.length - 1 }, true); return
    }
    if (event.key === 'Enter') {
      const value = filtered[row]?.values[column]
      if (looksLikeJson(value)) { event.preventDefault(); openJson(`${columnLabel(column)} · row ${row + 1}`, value, event.currentTarget); return }
    }
    let next = { row, column }
    switch (event.key) {
      case 'ArrowUp': next.row--; break
      case 'ArrowDown': next.row++; break
      case 'ArrowLeft': next.column--; break
      case 'ArrowRight': next.column++; break
      case 'Home': next.column = 0; if (event.ctrlKey || event.metaKey) next.row = 0; break
      case 'End': next.column = result.columns.length - 1; if (event.ctrlKey || event.metaKey) next.row = filtered.length - 1; break
      default: return
    }
    event.preventDefault()
    next.row = Math.max(0, Math.min(filtered.length - 1, next.row))
    next.column = Math.max(0, Math.min(result.columns.length - 1, next.column))
    select(next, event.shiftKey)
  }

  function spacer(rows:number) {
    return rows > 0 && <tr aria-hidden="true" className="query-grid-spacer"><td colSpan={result.columns.length + 1} style={{ height:rows * ROW_HEIGHT }} /></tr>
  }

  return <div className="query-grid-panel">
    <div className="query-grid-toolbar">
      <span className="query-row-count">{filtered.length.toLocaleString()} / {result.rows.length.toLocaleString()} rows</span>
      {hasFilters && <button type="button" className="query-tool" onClick={clearFilters}>Clear filters</button>}
      <button type="button" className="query-tool" disabled={!selected} onClick={() => void copy()}>Copy selection</button>
      <label className="query-check" title="Headers apply only when copying multiple cells"><input type="checkbox" checked={includeHeaders} disabled={selected <= 1} onChange={e => setIncludeHeaders(e.target.checked)} />With headers</label>
      <button type="button" className="query-tool" onClick={() => { downloadCsv(`${targetName}-results.csv`, result.columns, filtered.map(row => row.values)); setNotice(`Exported ${filtered.length} rows.`) }}>Export CSV</button>
      <button type="button" className="query-tool" title="Script the filtered rows as INSERT statements; identity columns are left to the database" onClick={e => { insertTrigger.current = e.currentTarget; setInsertRows(filtered.map(row => row.values)) }}>Export INSERT</button>
      <button type="button" className="query-tool" onClick={e => openJson('JSON viewer', '', e.currentTarget)}>JSON viewer</button>
    </div>
    {result.truncated && <p className="query-truncation">Result limit reached. Filtering, sorting, and export apply only to the {result.rows.length.toLocaleString()} returned rows. Narrow the query to retrieve other rows.</p>}
    <div className="query-grid-scroll" ref={scroll} onScroll={e => setScrollTop(e.currentTarget.scrollTop)}>
      <table ref={table} className="query-data-grid" role="grid" aria-label={`Query results for ${targetName}`} aria-multiselectable="true" aria-rowcount={filtered.length + 1}>
        <colgroup><col style={{ width:54 }} />{result.columns.map((_, column) => <col key={column} style={{ width:widths[column] ?? 180 }} />)}</colgroup>
        <thead><tr aria-rowindex={1}>
          <th className="query-row-number" scope="col" aria-label="Row number">#</th>
          {result.columns.map((name, column) => <th key={column} scope="col" aria-label={columnNames[column]} aria-sort={sort?.column === column ? sort.direction === 1 ? 'ascending' : 'descending' : 'none'}
            onContextMenu={e => openMenu(e, column)} onKeyDown={e => { if (e.key === 'ContextMenu' || (e.shiftKey && e.key === 'F10')) openMenu(e, column) }}>
            <div className="query-column-heading">
              <button type="button" className="query-column-sort" title={`Sort by ${columnNames[column]}`} onClick={() => changeSort(column, sort?.column === column ? sort.direction === 1 ? -1 : undefined : 1)}><span>{name || '(unnamed)'}</span><span aria-hidden="true">{sort?.column === column ? sort.direction === 1 ? '↑' : '↓' : '↕'}</span></button>
              <button type="button" className="query-column-menu" aria-label={`Column actions for ${columnNames[column]}`} aria-haspopup="menu" onClick={e => openMenu(e, column)}>⋯</button>
            </div>
            <input ref={element => { filterInputs.current[column] = element }} type="search" className="query-column-filter" aria-label={`Filter ${columnNames[column]}`} placeholder="Filter…" value={filters[column] ?? ''} onChange={e => changeFilter(column, e.target.value)} />
            <span className="query-column-resize" role="separator" tabIndex={0} aria-label={`Resize column ${name || column + 1}`} aria-orientation="vertical" aria-valuenow={widths[column] ?? 180} aria-valuemin={72} aria-valuemax={800}
              onPointerDown={e => { resize.current = { column, x:e.clientX, width:widths[column] ?? 180 }; e.currentTarget.setPointerCapture(e.pointerId); e.preventDefault() }}
              onPointerMove={e => {
                const drag = resize.current
                if (drag?.column !== column) return
                // Pointer release can clear the drag before React runs the updater.
                const width = Math.max(72, Math.min(800, drag.width + e.clientX - drag.x))
                setWidths(w => ({ ...w, [column]:width }))
              }}
              onPointerUp={() => { resize.current = undefined }} onLostPointerCapture={() => { resize.current = undefined }}
              onKeyDown={e => { if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') { e.preventDefault(); setWidths(w => ({ ...w, [column]:Math.max(72, Math.min(800, (w[column] ?? 180) + (e.key === 'ArrowLeft' ? -10 : 10))) })) } }} />
          </th>)}
        </tr></thead>
        <tbody>{renderedRows.map((row, index) => {
          const item = filtered[row]
          return <Fragment key={item.index}>
            {spacer(row - (renderedRows[index - 1] ?? -1) - 1)}
            <tr aria-rowindex={row + 2} className={row % 2 ? 'query-grid-stripe' : undefined}>
              <th scope="row" className="query-row-number"><button type="button" aria-label={`Select row ${row + 1}`} onClick={() => { setAnchor({ row, column:0 }); select({ row, column:result.columns.length - 1 }, true) }}>{row + 1}</button></th>
              {result.columns.map((_, column) => {
                const value = item.values[column], isActive = active.row === row && active.column === column
                const isSelected = row >= top && row <= bottom && column >= left && column <= right
                const isJson = looksLikeJson(value)
                return <td key={column} role="gridcell" tabIndex={isActive ? 0 : -1} data-row={row} data-column={column} aria-selected={isSelected}
                  className={`${isSelected ? 'selected' : ''} ${isActive ? 'active-cell' : ''} ${typeof value === 'number' ? 'numeric-cell' : ''} ${isJson ? 'has-json' : ''}`}
                  title={value == null ? 'NULL' : cellText(value)} onClick={e => select({ row, column }, e.shiftKey)} onKeyDown={e => handleKey(e, row, column)} onContextMenu={e => openMenu(e, column, row)}>
                  {value == null ? <span className="null-value">NULL</span> : cellText(value)}
                  {isJson && <button type="button" className="query-json-badge" title="View formatted JSON" aria-label={`View JSON for ${columnLabel(column)}, row ${row + 1}`}
                    onMouseDown={e => e.stopPropagation()} onClick={e => { e.stopPropagation(); openJson(`${columnLabel(column)} · row ${row + 1}`, value, e.currentTarget) }}>{'{ }'}</button>}
                </td>
              })}
            </tr>
          </Fragment>
        })}{spacer(filtered.length - (renderedRows.at(-1) ?? -1) - 1)}</tbody>
      </table>
      {!filtered.length && <div className="query-grid-empty">{hasFilters ? 'No rows match the column filters.' : 'Query completed. No rows returned.'}</div>}
    </div>
    <div className="query-grid-footer">
      <span>{selected} cell{selected === 1 ? '' : 's'} selected <span className="query-grid-help">· Shift+click to select a range · Ctrl+C to copy</span></span>
      <span role="status">{notice}</span>
      {footerAction}
    </div>
    {menu && <ContextMenu menu={menu} onClose={closeMenu} />}
    {jsonPreview && <JsonPreviewDialog label={jsonPreview.label} initialValue={jsonPreview.value} onClose={closeJson} />}
    {insertRows && <InsertScriptDialog targetId={targetId} targetName={targetName} sql={sql} columns={result.columns} rows={insertRows} truncated={result.truncated} onClose={closeInsert} />}
  </div>
}
