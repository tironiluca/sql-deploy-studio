import { forwardRef, useImperativeHandle, useLayoutEffect, useRef, useState } from 'react'
import { errorLine } from '../errors'
import { formatSql } from '../sql/format'
import { useSqlPreferences } from '../sql/preferences'
import type { QueryEditorHandle, QueryEditorProps } from './QueryEditor'

// Native selection handles and IME composition on phones. The document owns
// the range so switching tabs never silently expands a selection to a script.
export default forwardRef<QueryEditorHandle, QueryEditorProps>(function TouchQueryEditor(props, ref) {
  const input = useRef<HTMLTextAreaElement>(null)
  const search = useRef<HTMLInputElement>(null)
  const [finding, setFinding] = useState(false)
  const [missing, setMissing] = useState(false)
  const { preferences } = useSqlPreferences()

  useLayoutEffect(() => {
    const [start, end] = props.range ?? [0, 0]
    input.current!.setSelectionRange(start, end)
  }, [props.documentId])

  function position() {
    const { value, selectionStart:start, selectionEnd:end } = input.current!
    const before = value.slice(0, end)
    props.onPosition(before.split('\n').length, end - before.lastIndexOf('\n'), start !== end, [start,end])
  }
  function replace(text:string, all = false, select = false) {
    const el = input.current!
    el.setRangeText(text, all ? 0 : el.selectionStart, all ? el.value.length : el.selectionEnd, select ? 'select' : 'end')
    props.onChange(el.value)
    position()
    el.focus()
  }
  function findNext() {
    const term = search.current!.value
    if (!term) return
    const el = input.current!
    const next = el.value.indexOf(term, el.selectionEnd)
    const start = next < 0 ? el.value.indexOf(term) : next
    setMissing(start < 0)
    if (start < 0) return
    el.focus()
    el.setSelectionRange(start, start + term.length)
    position()
  }
  useImperativeHandle(ref, () => ({
    getSql() {
      const { value, selectionStart:start, selectionEnd:end } = input.current!
      return start === end ? value : value.slice(start, end)
    },
    getStartLine() {
      const { value, selectionStart:start, selectionEnd:end } = input.current!
      return start === end ? 1 : value.slice(0, start).split('\n').length
    },
    insert(text) { replace(text) },
    format() {
      if (props.engine === 'mixed') return
      const { value, selectionStart:start, selectionEnd:end } = input.current!
      const all = start === end
      try {
        replace(formatSql(all ? value : value.slice(start, end), preferences.format,
          props.engine === 'sqlserver' ? 'tsql' : props.engine), all, !all)
        props.onError('')
      } catch (error) { props.onError(errorLine(error, 'Could not format SQL.')) }
    },
    find() { setFinding(true); search.current?.focus() },
    focus() { input.current?.focus() },
  }))

  return <div className="touch-query-editor">
    {finding && <form onSubmit={event => { event.preventDefault(); findNext() }}>
      <input ref={search} className="input" autoFocus aria-label="Find in query" onChange={() => setMissing(false)} />
      {missing && <small role="status">No match</small>}
      <button className="query-tool">Next</button>
      <button className="query-tool" type="button" onClick={() => { setFinding(false); setMissing(false) }}>Close</button>
    </form>}
    <textarea ref={input} aria-label="SQL query editor" autoComplete="off" autoCorrect="off" autoCapitalize="none"
      spellCheck={false} wrap={props.wordWrap ? 'soft' : 'off'} value={props.initialValue}
      onSelect={position} onChange={event => { props.onChange(event.currentTarget.value); position() }}
      onKeyDown={event => {
        if ((event.ctrlKey || event.metaKey) && event.key === 'Enter' && !event.nativeEvent.isComposing) {
          event.preventDefault()
          props.onRun()
        }
      }} />
  </div>
})
