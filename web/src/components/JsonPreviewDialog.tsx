import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { formatJson, minifyJson } from '../sql/json'
import { createJsonTree, searchJsonTree, type JsonTreeNode } from '../sql/jsonTree'

const PAGE_SIZE = 100
type Search = ReturnType<typeof searchJsonTree>

function JsonBranch({ node, depth, defaultDepth, search, onCopyPath }:{ node:JsonTreeNode, depth:number, defaultDepth:number, search?:Search, onCopyPath:(path:string) => void }) {
  const [open, setOpen] = useState(depth < defaultDepth)
  const [limit, setLimit] = useState(PAGE_SIZE)
  const children = node.children
  const array = Array.isArray(node.value)
  const expandable = !!children?.length
  // A matching container key exposes its contents; other branches retain only matching paths.
  const childSearch = search?.matches.has(node.path) ? undefined : search
  const shown = children?.filter(child => !childSearch || childSearch.visible.has(child.path)) ?? []
  const count = children ? `${children.length} ${array ? children.length === 1 ? 'item' : 'items' : children.length === 1 ? 'property' : 'properties'}` : ''
  const value = children ? `${array ? '[' : '{'}${open && expandable ? '' : expandable ? ' … ' : ''}${open && expandable ? '' : array ? ']' : '}'}` : JSON.stringify(node.value)
  const type = node.value === null ? 'null' : typeof node.value

  return <div className="json-tree-node">
    <div className={`json-tree-row${search?.matches.has(node.path) ? ' is-match' : ''}`} title={node.path}>
      {expandable ? <button type="button" className="json-tree-toggle" aria-expanded={open} aria-label={`${open ? 'Collapse' : 'Expand'} ${node.path}`} onClick={() => setOpen(!open)}>
        <svg width="12" height="12" viewBox="0 0 12 12" aria-hidden="true"><path d="m4 2 4 4-4 4" fill="none" stroke="currentColor" strokeWidth="1.5" /></svg>
      </button> : <span className="json-tree-spacer" />}
      <span className="json-tree-content">
        {node.label && <><span className={/^\d+$/.test(node.label) ? 'json-tree-index' : 'json-tree-key'}>{node.label}</span><span className="json-tree-punctuation">: </span></>}
        <span className={children ? 'json-tree-punctuation' : `json-tree-${type}`}>{value}</span>
        {children && <span className="json-tree-count">{count}</span>}
      </span>
      <button type="button" className="json-tree-copy" title={`Copy path: ${node.path}`} aria-label={`Copy path ${node.path}`} onClick={() => onCopyPath(node.path)}>
        <svg width="13" height="13" viewBox="0 0 16 16" aria-hidden="true"><path d="M5.5 5.5h8v8h-8zM10.5 3V1.5h-9v9H3" fill="none" stroke="currentColor" strokeWidth="1.2" /></svg>
      </button>
    </div>
    {expandable && open && <div className="json-tree-children">
      {shown.slice(0, limit).map(child => <JsonBranch key={child.path} node={child} depth={depth + 1} defaultDepth={defaultDepth} search={childSearch} onCopyPath={onCopyPath} />)}
      {shown.length > limit && <button type="button" className="query-tool json-tree-more" onClick={() => setLimit(limit + PAGE_SIZE)}>Show {Math.min(PAGE_SIZE, shown.length - limit)} more <span>({shown.length - limit} remaining)</span></button>}
      <div className="json-tree-end">{array ? ']' : '}'}</div>
    </div>}
  </div>
}

export default function JsonPreviewDialog({ label, initialValue, onClose }:{ label:string, initialValue:string, onClose:() => void }) {
  const [text, setText] = useState(() => {
    if (!initialValue.trim()) return ''
    try { return formatJson(initialValue) } catch { return initialValue }
  })
  const [view, setView] = useState<'tree'|'source'>(() => {
    try { JSON.parse(initialValue); return 'tree' } catch { return 'source' }
  })
  const [notice, setNotice] = useState('')
  const [query, setQuery] = useState('')
  const [wrap, setWrap] = useState(true)
  const [defaultDepth, setDefaultDepth] = useState(2)
  const [revision, setRevision] = useState(0)
  const dialog = useRef<HTMLDivElement>(null)
  const area = useRef<HTMLTextAreaElement>(null)
  const tree = useRef<HTMLDivElement>(null)
  const parsed = useMemo(() => {
    if (!text.trim()) return { error:'' }
    try { return { root:createJsonTree(JSON.parse(text)), error:'' } }
    catch (error) { return { error:error instanceof Error ? error.message : 'Not valid JSON.' } }
  }, [text])
  const search = useMemo(() => parsed.root && query.trim() ? searchJsonTree(parsed.root, query) : undefined, [parsed.root, query])

  useEffect(() => { (view === 'source' ? area.current : tree.current)?.focus() }, [view])

  function onKeyDown(e:KeyboardEvent) {
    e.stopPropagation()
    if (e.key === 'Escape') { e.preventDefault(); onClose() }
    if (e.key !== 'Tab') return
    const focusable = Array.from(dialog.current!.querySelectorAll<HTMLElement>('button:not(:disabled), input:not(:disabled), textarea, [tabindex="0"]'))
      .filter(element => element.getClientRects().length)
    const first = focusable[0], last = focusable[focusable.length - 1]
    if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last?.focus() }
    else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first?.focus() }
  }
  function expand(depth:number) { setDefaultDepth(depth); setRevision(value => value + 1) }
  function changeQuery(value:string) { setQuery(value); expand(value.trim() ? Infinity : 2) }
  function transform(minify:boolean) {
    try { setText(minify ? minifyJson(text) : formatJson(text)); setNotice('') } catch { setNotice('Fix the JSON syntax before formatting.') }
  }
  async function copy(value = text, path = false) {
    try { await navigator.clipboard.writeText(value); setNotice(path ? 'Path copied to clipboard.' : 'Copied to clipboard.') }
    catch { setNotice('Clipboard access failed.') }
  }
  async function paste() {
    try {
      const clipped = await navigator.clipboard.readText()
      try { setText(formatJson(clipped)); setView('tree') } catch { setText(clipped); setView('source') }
      changeQuery('')
      setNotice('Pasted from clipboard.')
    } catch { setNotice('Clipboard access failed. Use Source and press Ctrl+V to paste.') }
  }

  return <div className="json-preview-overlay" onMouseDown={e => { if (e.target === e.currentTarget) onClose() }}>
    <div ref={dialog} className="json-preview-dialog" role="dialog" aria-modal="true" aria-label={`JSON preview — ${label}`} onKeyDown={onKeyDown}>
      <div className="json-preview-header">
        <div className="json-preview-title"><span className="json-preview-icon" aria-hidden="true">{'{ }'}</span><div><h3>{label}</h3><span className="json-preview-subtitle">JSON viewer</span></div></div>
        <button type="button" className="query-tool" onClick={onClose} aria-label="Close JSON preview">✕</button>
      </div>
      <div className="json-preview-toolbar">
        <div className="json-preview-views" role="group" aria-label="JSON view">
          <button type="button" className="query-tool" aria-pressed={view === 'tree'} disabled={!parsed.root} title={!parsed.root ? 'Enter valid JSON in Source to view the tree' : 'Explore collapsible JSON'} onClick={() => setView('tree')}>Tree</button>
          <button type="button" className="query-tool" aria-pressed={view === 'source'} onClick={() => setView('source')}>Source</button>
        </div>
        <span className="query-command-divider" aria-hidden="true" />
        {view === 'tree' ? <>
          <button type="button" className="query-tool" onClick={() => expand(Infinity)}>Expand all</button>
          <button type="button" className="query-tool" onClick={() => expand(0)}>Collapse all</button>
        </> : <>
          <button type="button" className="query-tool" onClick={() => transform(false)}>Format</button>
          <button type="button" className="query-tool" onClick={() => transform(true)}>Minify</button>
        </>}
        <div className="json-preview-actions">
          <button type="button" className="query-tool" aria-pressed={wrap} onClick={() => setWrap(!wrap)}>Wrap lines</button>
          <button type="button" className="query-tool" onClick={() => void copy()}>Copy</button>
          <button type="button" className="query-tool" onClick={() => void paste()}>Paste</button>
        </div>
      </div>
      {view === 'tree' && <div className="json-preview-search">
        <svg width="15" height="15" viewBox="0 0 16 16" aria-hidden="true"><circle cx="6.5" cy="6.5" r="4.5" fill="none" stroke="currentColor" /><path d="m10 10 4 4" stroke="currentColor" /></svg>
        <input aria-label="Search JSON keys and values" placeholder="Search keys and values…" value={query} onChange={e => changeQuery(e.target.value)} />
        {query && <><span className="json-search-count" role="status">{search?.matches.size ?? 0} match{search?.matches.size === 1 ? '' : 'es'}</span><button type="button" className="query-tool" aria-label="Clear JSON search" onClick={() => changeQuery('')}>✕</button></>}
      </div>}
      {parsed.error && <p className="query-inline-error" role="alert">Invalid JSON: {parsed.error}</p>}
      {view === 'tree' && parsed.root ? <div ref={tree} className={`json-preview-tree${wrap ? ' wrap-lines' : ''}`} role="region" aria-label={`JSON tree — ${label}`} tabIndex={0}>
        {search && !search.matches.size ? <div className="json-tree-empty">No matching keys or values.</div> : <JsonBranch key={`${revision}:${query}`} node={parsed.root} depth={0} defaultDepth={defaultDepth} search={search} onCopyPath={path => void copy(path, true)} />}
      </div> : <textarea ref={area} className="json-preview-text" spellCheck={false} wrap={wrap ? 'soft' : 'off'} aria-label={`JSON content — ${label}`}
        value={text} placeholder="Paste or type JSON here…" onChange={e => { setText(e.target.value); setNotice('') }} />}
      <div className="json-preview-footer">
        <span>{parsed.error ? 'Invalid JSON' : parsed.root ? `Valid JSON · ${parsed.root.children ? Array.isArray(parsed.root.value) ? 'Array' : 'Object' : parsed.root.value === null ? 'Null' : typeof parsed.root.value}` : 'Enter JSON to get started'}</span>
        <span role="status" className="json-preview-notice">{notice}</span>
        <span className="json-preview-local">Changes stay in this viewer</span>
      </div>
    </div>
  </div>
}
