import { useEffect, useId, useRef, useState, type PointerEvent as ReactPointerEvent, type KeyboardEvent as ReactKeyboardEvent, type Ref } from 'react'
import { renderSql } from '../../sql/highlight'
import { downloadSql } from '../../sql/results'

const iconPaths = {
  play:'M7 4.5v15l12-7.5z', swap:'M4 8h14m-4-4 4 4-4 4M20 16H6m4-4-4 4 4 4', sliders:'M4 7h9M17 7h3M4 17h3M11 17h9M13 5v4M7 15v4',
  script:'M7 3h7l5 5v13H7zM14 3v5h5M10 13h6M10 17h6', download:'M12 4v11m-4-4 4 4 4-4M5 20h14', copy:'M9 9h10v11H9zM5 15V4h10', check:'m5 12 5 5 9-10',
  chevronDown:'m6 9 6 6 6-6', chevronRight:'m9 6 6 6-6 6', chevronUp:'m6 15 6-6 6 6', plus:'M12 5v14M5 12h14', minus:'M5 12h14', pencil:'m4 20 4-1 11-11-3-3L5 16zM13 6l3 3',
  equal:'M5 9h14M5 15h14', up:'M12 19V5m-6 6 6-6 6 6', down:'M12 5v14m-6-6 6 6 6-6', close:'m6 6 12 12M18 6 6 18', warning:'M12 3 2 20h20zM12 10v5M12 17.5v.5',
  migration:'M4 6h10M4 12h16M4 18h10m4-14 3 2-3 2M14 16l3 2-3 2', rename:'M4 7h9M4 12h6m-6 5h9m5-12 3 3-8 8-4 1 1-4z', order:'M8 4v16m-4-4 4 4 4-4M16 20V4m-4 4 4-4 4 4',
  collapse:'M6 9l6-5 6 5M6 15l6 5 6-5', expand:'M6 5l6 5 6-5M6 19l6-5 6 5', undo:'M9 14 4 9l5-5M4 9h10a6 6 0 0 1 0 12h-3', ban:'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18ZM6 6l12 12',
  info:'M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18ZM12 11v5M12 7.5v.5', database:'M18 5c0 1.7-3.1 3-7 3S4 6.7 4 5s3.1-3 7-3 7 1.3 7 3ZM4 5v12c0 1.7 3.1 3 7 3s7-1.3 7-3V5M4 11c0 1.7 3.1 3 7 3s7-1.3 7-3',
} as const
export type IconName = keyof typeof iconPaths

export function Icon({ name, size = 16 }: { name: IconName, size?: number }) {
  return <svg className="schema-icon" viewBox="0 0 24 24" width={size} height={size} fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={iconPaths[name]} /></svg>
}

const glyphs: Record<string, string> = { Schema:'Sc', Table:'T', View:'V', StoredProcedure:'P', Function:'ƒ', Trigger:'Tg', Sequence:'#', Synonym:'Sy', UserDefinedType:'At', TableType:'Tt' }
export function TypeGlyph({ type }: { type: string }) {
  return <span className={`schema-type-glyph glyph-${type}`} aria-hidden="true">{glyphs[type] || type.slice(0, 2)}</span>
}

/** A checkbox that can show the mixed state of a group of children. */
export function TriCheckbox({ checked, indeterminate = false, ...props }: { checked: boolean, indeterminate?: boolean, disabled?: boolean, onChange: (checked: boolean) => void, 'aria-label': string }) {
  const ref = useRef<HTMLInputElement>(null)
  useEffect(() => { if (ref.current) ref.current.indeterminate = indeterminate && !checked }, [indeterminate, checked])
  return <input ref={ref} type="checkbox" checked={checked} disabled={props.disabled} aria-label={props['aria-label']} onChange={event => props.onChange(event.target.checked)} />
}

/**
 * Draggable divider between two stacked panes. `value` is the pixel size of
 * the pane it resizes; `invert` is for a pane that sits below the divider.
 */
export function Splitter({ value, onChange, min, max, invert = false, label }: { value: number, onChange: (value: number) => void, min: number, max: number, invert?: boolean, label: string }) {
  const drag = useRef<{ y: number, value: number }>()
  const clamp = (next: number) => Math.min(max, Math.max(min, Math.round(next)))
  const direction = invert ? -1 : 1
  function start(event: ReactPointerEvent<HTMLDivElement>) { event.currentTarget.setPointerCapture(event.pointerId); drag.current = { y: event.clientY, value } }
  function move(event: ReactPointerEvent<HTMLDivElement>) { if (drag.current) onChange(clamp(drag.current.value + direction * (event.clientY - drag.current.y))) }
  function key(event: ReactKeyboardEvent<HTMLDivElement>) {
    const step = event.shiftKey ? 80 : 24
    if (event.key === 'ArrowUp') onChange(clamp(value - direction * step))
    else if (event.key === 'ArrowDown') onChange(clamp(value + direction * step))
    else return
    event.preventDefault()
  }
  return <div className="schema-splitter" role="separator" aria-orientation="horizontal" aria-label={label} aria-valuenow={value} aria-valuemin={min} aria-valuemax={max} tabIndex={0}
    onPointerDown={start} onPointerMove={move} onPointerUp={() => { drag.current = undefined }} onPointerCancel={() => { drag.current = undefined }} onKeyDown={key} />
}

/** Line-numbered, highlighted SQL listing used by every generated script. */
export function ScriptView({ text, label, highlight, containerRef, className = '' }: { text: string, label: string, highlight: boolean, containerRef?: Ref<HTMLDivElement>, className?: string }) {
  const lines = text.replace(/\r\n/g, '\n').split('\n')
  return <div ref={containerRef} className={`sql-code schema-script-text ${className}`} role="region" tabIndex={0} aria-label={label}>
    {lines.map((line, index) => <div className="schema-script-line" data-line-number={index + 1} key={index}><span aria-hidden="true">{index + 1}</span><code>{renderSql(line, highlight)}</code></div>)}
  </div>
}

export function CopyButton({ text, label = 'Copy', ariaLabel, disabled }: { text: string, label?: string, ariaLabel?: string, disabled?: boolean }) {
  const [state, setState] = useState<'idle' | 'copied' | 'failed'>('idle')
  const timer = useRef<number>()
  useEffect(() => () => window.clearTimeout(timer.current), [])
  async function copy() {
    try { await navigator.clipboard.writeText(text); setState('copied') } catch { setState('failed') }
    window.clearTimeout(timer.current); timer.current = window.setTimeout(() => setState('idle'), 1800)
  }
  return <button type="button" className="schema-tool" disabled={disabled} aria-label={ariaLabel} onClick={() => void copy()}>
    <Icon name={state === 'copied' ? 'check' : 'copy'} />{state === 'copied' ? 'Copied' : state === 'failed' ? 'Copy failed' : label}
  </button>
}

export function DownloadButton({ fileName, text, label = 'Download .sql', ariaLabel }: { fileName: string, text: string, label?: string, ariaLabel?: string }) {
  return <button type="button" className="schema-tool" aria-label={ariaLabel} onClick={() => downloadSql(fileName, text)}><Icon name="download" />{label}</button>
}

export const scriptFileName = (...parts: string[]) => `${parts.join('-').replace(/[^\w.-]+/g, '_').replace(/_+/g, '_')}.sql`

/** Which database a generated adjustment script changes. */
export function SideSelector({ side, onChange, sourceLabel, destinationLabel, disabled }: { side: 'Source' | 'Destination', onChange: (side: 'Source' | 'Destination') => void, sourceLabel: string, destinationLabel: string, disabled?: boolean }) {
  const name = useId()
  return <div className="schema-side" role="radiogroup" aria-label="Side to change">
    <span className="schema-side-label">Change</span>
    {([['Destination', destinationLabel], ['Source', sourceLabel]] as const).map(([value, text]) =>
      <label key={value} className={side === value ? 'active' : ''}><input type="radio" name={name} checked={side === value} disabled={disabled} onChange={() => onChange(value)} />{value}{' '}<small>{text}</small></label>)}
  </div>
}
