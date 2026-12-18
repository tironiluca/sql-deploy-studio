import { useRef, useState } from 'react'
import { useSqlPreferences } from '../sql/preferences'
import { renderSql } from '../sql/highlight'
import { formatSql } from '../sql/format'
import { errorLine } from '../errors'

// Classic "invisible textarea over a highlighted <pre>" editor: the textarea
// stays in normal flow (so its `rows` attribute drives the box size), and the
// <pre> is absolutely positioned to fill that same box and scrolled in sync.
export default function SqlEditor({ value, onChange, rows = 8, placeholder, ariaLabel, className }: {
  value: string
  onChange: (next: string) => void
  rows?: number
  placeholder?: string
  ariaLabel?: string
  className?: string
}) {
  const { preferences } = useSqlPreferences()
  const [formatError, setFormatError] = useState('')
  const highlightRef = useRef<HTMLPreElement>(null)

  function syncScroll(event: React.UIEvent<HTMLTextAreaElement>) {
    if (!highlightRef.current) return
    highlightRef.current.scrollTop = event.currentTarget.scrollTop
    highlightRef.current.scrollLeft = event.currentTarget.scrollLeft
  }

  function applyFormat() {
    setFormatError('')
    try { onChange(formatSql(value, preferences.format)) }
    catch (e) { setFormatError(errorLine(e, 'Could not format this SQL.')) }
  }

  return (
    <div className={`sql-editor ${className || ''}`}>
      <div className="sql-editor-toolbar">
        <button type="button" className="btn nav-button" onClick={applyFormat} disabled={!value.trim()}>Format SQL</button>
        {formatError && <span className="error-message sql-editor-error">Could not format: {formatError}</span>}
      </div>
      <div className="sql-editor-surface">
        <pre ref={highlightRef} className="sql-editor-highlight" aria-hidden="true">{renderSql(value, preferences.highlightEnabled)}{'\n'}</pre>
        <textarea
          className="sql-editor-input"
          rows={rows}
          spellCheck={false}
          placeholder={placeholder}
          aria-label={ariaLabel}
          value={value}
          onChange={e => onChange(e.target.value)}
          onScroll={syncScroll}
        />
      </div>
    </div>
  )
}
