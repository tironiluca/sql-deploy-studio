import { type CSSProperties, type KeyboardEvent, useEffect, useRef, useState } from 'react'
import * as api from '../api'
import { engineNames, selectedEngine } from '../connections'
import type { QueryEditorHandle, QueryEditorModels, QueryMetadata } from '../components/QueryEditor'
import QueryObjectExplorer, { type ObjectTreeState } from '../components/QueryObjectExplorer'
import QueryDocumentPane from '../components/QueryDocumentPane'
import StudioIcon from '../components/QueryStudioIcon'
import type { QueryDocument } from '../sql/queryDocument'
import { objectKey } from '../sql/completion'
import { catalogObjects } from '../sql/explorer'
import '../styles/query.css'
import QueryConnectionExplorer, { connectionDescription, type ExplorerView } from '../components/QueryConnectionExplorer'
import SavedQueries from '../components/SavedQueries'
import { useWorkspace, useWorkspacePermission } from '../workspace'
import { useSqlPreferences } from '../sql/preferences'
import { defaultQueryTarget, withDefaultConnection } from '../sql/queryDefaults'
import { errorMessage } from '../errors'

function newDocument(number:number, sql = '', selected:string[] = [], suggestionTarget = ''):QueryDocument {
  return { panelVisible:true, editorShare:48, comparisonExpanded:false, position:{ line:1, column:1, selected:false }, id:`query-${number}`, name:`Query-${number}.sql`, sql, savedSql:sql, selected, suggestionTarget,
    results:[], batchEvents:[], activeTarget:'', output:'results', error:'', editorError:'', loading:false, cancelled:false, compareMode:false,
    comparison:{ baseline:'', compared:'', keyColumns:[], showUnchanged:false }, parameters:[], parameterValues:{}, savedParameters:'[]' }
}
function isDirty(document:QueryDocument) { return document.sql!==document.savedSql || JSON.stringify(document.parameters)!==document.savedParameters }
export type QueryPreselect = { sql:string, targetId?:string, nonce:number }

export default function QueryPage({ isActive = true, preselect }:{ isActive?:boolean, preselect?:QueryPreselect }) {
  const canQuery=useWorkspacePermission('Query')
  const canExecuteScripts=useWorkspacePermission('Deploy')
  const [documents, setDocuments] = useState(() => [newDocument(1, 'SELECT *\nFROM ')])
  const [activeDocumentId, setActiveDocumentId] = useState('query-1')
  const [paneDocumentIds, setPaneDocumentIds] = useState(['query-1'])
  const [paneShare, setPaneShare] = useState(50)
  const paneArea = useRef<HTMLDivElement>(null)
  const paneResize = useRef(false)
  const editorModels = useRef<QueryEditorModels>(new Map())
  const editors = useRef(new Map<string, QueryEditorHandle>())
  const getEditor = (id = activeDocumentId) => editors.current.get(id)
  function registerEditor(id:string, handle:QueryEditorHandle | null) {
    if (handle) editors.current.set(id, handle)
    else editors.current.delete(id)
  }
  const nextDocument = useRef(2)
  const documentTabs = useRef<Array<HTMLButtonElement | null>>([])
  const currentDocument = documents.find(document => document.id === activeDocumentId)!
  const { sql, selected, suggestionTarget, results, loading, compareMode, position, panelVisible } = currentDocument
  function updateDocument(id:string, patch:Partial<QueryDocument>) {
    setDocuments(current => current.map(document => document.id === id ? { ...document, ...patch } : document))
  }
  function setSelected(selected:string[]) {
    const next = targets.filter(target => selected.includes(target.id))
    const dialect = selectedEngine(next)
    // Keep an explicit suggestions database when it speaks the same SQL dialect.
    const switchCatalog = next.length > 0 && dialect !== 'mixed' && dialect !== (suggestionConnection?.engine ?? 'sqlserver')
    updateDocument(activeDocumentId, { selected, ...(switchCatalog ? { suggestionTarget:selected[0] } : {}) })
  }
  const setSuggestionTarget = (suggestionTarget:string) => updateDocument(activeDocumentId, { suggestionTarget })
  const togglePanel = () => updateDocument(activeDocumentId, { panelVisible:!panelVisible })
  const [targets, setTargets] = useState<api.Target[]>([])
  const [targetsError, setTargetsError] = useState('')
  const [refresh, setRefresh] = useState(0)
  const [source, setSource] = useState<{ targetId:string, revision:number, metadata:QueryMetadata }>()
  const [catalogLoading, setCatalogLoading] = useState(false)
  const [catalogError, setCatalogError] = useState('')
  const [targetsLoading, setTargetsLoading] = useState(true)
  const [targetRefresh, setTargetRefresh] = useState(0)
  const { session } = useWorkspace()
  const { preferences:{ query:queryDefaults }, setPreferences, accountError } = useSqlPreferences()
  const defaultConnection = queryDefaults.defaultConnections[session.workspaceId]
  // Settings choose how a session starts; the toolbar toggles change it for this session only.
  const [wordWrap, setWordWrap] = useState(queryDefaults.wordWrap)
  const [rememberQueries,setRememberQueries]=useState(queryDefaults.keepHistory)
  useEffect(() => setWordWrap(queryDefaults.wordWrap), [queryDefaults.wordWrap])
  useEffect(() => setRememberQueries(queryDefaults.keepHistory), [queryDefaults.keepHistory])
  // Keep the editor stable across rotation and virtual keyboard resizes.
  const [touch] = useState(() => window.matchMedia('(pointer: coarse)').matches)
  const [toolsOpen, setToolsOpen] = useState(false)
  const [sidebar, setSidebar] = useState(!touch)
  const needsCatalog = !touch || sidebar
  const [focused, setFocused] = useState(false)
  const [explorerView, setExplorerView] = useState<ExplorerView>('connections')
  const [objectTrees, setObjectTrees] = useState<Record<string, ObjectTreeState>>({})
  const [sidebarWidth, setSidebarWidth] = useState(() => {
    try { return Math.max(300, Math.min(520, Number(localStorage.getItem('query-sidebar-width')) || 340)) } catch { return 340 }
  })
  const running = useRef(new Map<string, AbortController>())
  const sidebarResize = useRef<{ x:number, width:number }>()
  const targetsInitialized = useRef(false)
  const metadata = source?.targetId === suggestionTarget && source.revision === refresh ? source.metadata : undefined
  const suggestionConnection = targets.find(target => target.id === suggestionTarget)
  const catalogEngine = suggestionConnection ? suggestionConnection.engine ?? 'sqlserver' : undefined
  const engine = selectedEngine(targets.filter(target=>selected.includes(target.id)))
  const engineLabel = engine === 'mixed' ? 'Multiple engines' : engineNames[engine]
  function executionIssue(document:QueryDocument) {
    const dialect = selectedEngine(targets.filter(target=>document.selected.includes(target.id)))
    if (dialect === 'mixed') return 'Select connections for a single database engine.'
    if (dialect === 'sqlserver') return ''
    if (!canExecuteScripts && !document.compareMode) return 'Running native scripts requires Deploy permission. Use Compare mode for read-only comparisons.'
    return ''
  }

  useEffect(() => {
    const executions = running.current
    const models = editorModels.current
    return () => {
      for (const controller of executions.values()) controller.abort()
      for (const entry of models.values()) entry.model.dispose()
      models.clear()
    }
  }, [])

  useEffect(()=>{const changed=()=>{setTargetRefresh(v=>v+1);setRefresh(v=>v+1)};window.addEventListener('credential-selection-changed',changed);return ()=>window.removeEventListener('credential-selection-changed',changed)},[])
  useEffect(() => {
    const changed = () => setTargetRefresh(value => value + 1)
    window.addEventListener(api.targetHeaderColorsChanged, changed)
    return () => window.removeEventListener(api.targetHeaderColorsChanged, changed)
  }, [])

  useEffect(() => {
    let active = true
    setTargetsLoading(true); setTargetsError('')
    api.listTargets().then((items:api.Target[]) => {
      if (!active) return
      if (!Array.isArray(items)) throw new Error('Could not load available connections.')
      setTargets(items)
      const initialLoad = !targetsInitialized.current
      targetsInitialized.current = true
      const startTarget = defaultQueryTarget(items, defaultConnection)
      setDocuments(current => current.map(document => ({ ...document,
        // Only the initial document inherits the default; imported scripts have explicit execution targets, including none for snapshots.
        selected:initialLoad && document.id === 'query-1' && !document.selected.length ? startTarget ? [startTarget.id] : [] : document.selected.filter(id => items.some(t => t.id === id)),
        suggestionTarget:items.some(t => t.id === document.suggestionTarget) ? document.suggestionTarget : startTarget?.id ?? '',
      })))
    }).catch(e => { if (active) setTargetsError(errorMessage(e, 'Could not load connections.')) })
      .finally(() => { if (active) setTargetsLoading(false) })
    return () => { active = false }
  }, [targetRefresh])

  useEffect(() => {
    let active = true
    setCatalogError(''); setSource(undefined)
    if (!needsCatalog || !catalogEngine) { setCatalogLoading(false); return }
    setCatalogLoading(true)
    api.getDatabaseCatalog(suggestionTarget).then(catalog => {
      if (!active) return
      const objects = catalogObjects(catalog, catalogEngine)
      const columnCache = new Map<string, Promise<api.DatabaseColumn[]>>()
      const parameterCache = new Map<string, Promise<api.DatabaseParameter[]>>()
      const metadata:QueryMetadata = {
        objects, engine:catalogEngine,
        loadRelationships: () => api.getDatabaseRelationships(suggestionTarget),
        loadColumns(object) {
          const key = objectKey(object)
          let promise = columnCache.get(key)
          if (!promise) {
            promise = api.getDatabaseColumns(suggestionTarget, object).catch(e => {
              columnCache.delete(key)
              if (active) setCatalogError(errorMessage(e, 'Could not load columns.'))
              throw e
            })
            columnCache.set(key, promise)
          }
          return promise
        },
        loadParameters(object) {
          const key = objectKey(object)
          let promise = parameterCache.get(key)
          if (!promise) {
            promise = api.getDatabaseParameters(suggestionTarget, object).catch(e => {
              parameterCache.delete(key)
              if (active) setCatalogError(errorMessage(e, 'Could not load parameters.'))
              throw e
            })
            parameterCache.set(key, promise)
          }
          return promise
        },
        // A definition can change between requests, so scripts are never cached.
        loadScript: (object, action) => api.getDatabaseObjectScript(suggestionTarget, object, action).then(result => result.script),
      }
      setSource({ targetId:suggestionTarget, revision:refresh, metadata })
    }).catch(e => { if (active) setCatalogError(errorMessage(e, 'Could not load database objects.')) })
      .finally(() => { if (active) setCatalogLoading(false) })
    return () => { active = false }
  }, [suggestionTarget, refresh, catalogEngine, needsCatalog])

  async function run(documentId = activeDocumentId) {
    const document = documents.find(document => document.id === documentId)
    if (!document) return
    const { selected, compareMode, sql, parameters, parameterValues } = document
    if(!canQuery){updateDocument(documentId, { error:'Your workspace role does not allow queries.' });return}
    if (executionIssue(document)) return
    const editor = getEditor(documentId)
    if (touch && !editor) return
    const query = editor?.getSql() ?? sql
    if (running.current.has(documentId) || selected.length < (compareMode ? 2 : 1) || !query.trim()) return
    const controller = new AbortController()
    running.current.set(documentId, controller)
    const started = performance.now()
    // Autocomplete follows the server the query runs on first, so suggestions match the executed schema.
    updateDocument(documentId, { suggestionTarget:selected[0], panelVisible:true, loading:true, cancelled:false, error:'', results:[], batchEvents:[], activeTarget:'', output:compareMode ? 'compare' : 'results', elapsed:undefined,
      runInfo:{ count:selected.length, sql:query, started:new Date().toLocaleTimeString(), compare:compareMode, lineOffset:(getEditor(documentId)?.getStartLine() ?? 1) - 1 } })
    try {
      const data = await api.runQueries([...selected], query,rememberQueries,parameters,parameterValues,compareMode, event => {
        if (controller.signal.aborted) return
        setDocuments(current => current.map(document => document.id !== documentId ? document : event.type === 'batch'
          ? { ...document, batchEvents:[...document.batchEvents, event] }
          : event.type === 'target' ? { ...document, results:[...document.results.filter(result => result.targetId !== event.result.targetId), event.result] } : document))
      }, controller.signal)
      controller.signal.throwIfAborted()
      const batchEvents = data.flatMap(item => (item.result?.batches ?? []).map(batch => ({ type:'batch' as const, targetId:item.targetId, targetName:item.targetName, batch })))
      const failed = (data.length > 0 && data.every(item => item.error)) || batchEvents.some(event => !event.batch.succeeded)
      updateDocument(documentId, { results:data, batchEvents, activeTarget:data[0]?.targetId ?? '', output:failed ? 'messages' : compareMode ? 'compare' : 'results' })
    } catch (e) { updateDocument(documentId, controller.signal.aborted
      ? { cancelled:true, output:'messages' }
      : { error:errorMessage(e, 'Query failed.'), output:'messages' }) }
    finally { updateDocument(documentId, { elapsed:performance.now() - started, loading:false }); running.current.delete(documentId) }
  }

  function addDocument(value = '', parameters:api.QueryParameter[] = [], targets?:string[], suggestions = suggestionTarget) {
    const document = newDocument(nextDocument.current++, value, targets ?? [...selected], suggestions)
    document.parameters = parameters
    document.savedParameters = JSON.stringify(parameters)
    document.editorShare = currentDocument.editorShare
    document.panelVisible = currentDocument.panelVisible
    setDocuments(current => [...current, document]); selectDocument(document.id)
    requestAnimationFrame(() => getEditor(document.id)?.focus())
  }
  function selectDocument(id:string) {
    setPaneDocumentIds(current => current.includes(id) ? current : current.map((pane, index) => index === Math.max(0, current.indexOf(activeDocumentId)) ? id : pane))
    setActiveDocumentId(id)
  }
  function toggleSplit() {
    if (paneDocumentIds.length > 1) { setPaneDocumentIds([activeDocumentId]); return }
    const existing = documents.find(document => document.id !== activeDocumentId)
    const other = existing ?? newDocument(nextDocument.current++, '', [...selected], suggestionTarget)
    if (!existing) setDocuments(current => [...current, other])
    setPaneDocumentIds([activeDocumentId, other.id])
  }
  // A script from the object explorer belongs to the database it was read from, so its tab runs there
  // by default instead of on whichever connections the current tab happens to have selected.
  const openObjectScript = (script:string) => addDocument(script, [], suggestionTarget ? [suggestionTarget] : undefined)
  // A comparison's update script changes the baseline, so its tab runs there and nowhere else.
  const openComparisonScript = (script:string, targetId:string) => addDocument(script, [], [targetId], targetId)
  const appliedPreselect = useRef<number>()
  useEffect(() => {
    if (!preselect || appliedPreselect.current === preselect.nonce) return
    appliedPreselect.current = preselect.nonce
    addDocument(preselect.sql, [], preselect.targetId ? [preselect.targetId] : [], preselect.targetId ?? '')
  }, [preselect])

  function closeDocument(id:string) {
    const document = documents.find(item => item.id === id)
    if (!document || document.loading) return
    if (isDirty(document) && !window.confirm(`Close ${document.name} and discard unsaved changes? Use the saved query library to keep SQL and parameter definitions first.`)) return
    const remaining = documents.filter(item => item.id !== id)
    let focusId = activeDocumentId
    if (!remaining.length) {
      const replacement = newDocument(nextDocument.current++, '', [...selected], suggestionTarget)
      setDocuments([replacement]); setActiveDocumentId(replacement.id); setPaneDocumentIds([replacement.id])
      focusId = replacement.id
    } else {
      setDocuments(remaining)
      const replacement = remaining.find(item => !paneDocumentIds.includes(item.id))
      const nextPanes = paneDocumentIds.flatMap(pane => pane !== id ? [pane] : replacement ? [replacement.id] : [])
      setPaneDocumentIds(nextPanes)
      if (id === activeDocumentId) { focusId = nextPanes[0]; setActiveDocumentId(focusId) }
    }
    requestAnimationFrame(() => getEditor(focusId)?.focus())
  }
  function handleDocumentKey(event:KeyboardEvent<HTMLButtonElement>, index:number) {
    let next:number
    switch (event.key) {
      case 'ArrowLeft': next = (index - 1 + documents.length) % documents.length; break
      case 'ArrowRight': next = (index + 1) % documents.length; break
      case 'Home': next = 0; break
      case 'End': next = documents.length - 1; break
      case 'Delete': event.preventDefault(); closeDocument(documents[index].id); return
      default: return
    }
    event.preventDefault(); selectDocument(documents[next].id); documentTabs.current[next]?.focus()
  }
  const latestRun = useRef(run)
  latestRun.current = run
  useEffect(() => {
    if (!isActive) return
    function shortcut(event:globalThis.KeyboardEvent) {
      if ((event.ctrlKey || event.metaKey) && event.altKey && event.key.toLowerCase() === 'n') { event.preventDefault(); addDocument() }
      else if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 'j') { event.preventDefault(); togglePanel() }
      else if (event.key === 'F5' && !event.defaultPrevented && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey) { event.preventDefault(); void latestRun.current() }
      else if (event.code === 'KeyF' && event.shiftKey && event.altKey && !event.ctrlKey && !event.metaKey && !event.defaultPrevented) { event.preventDefault(); getEditor()?.format() }
      else if (event.key === 'Escape' && !event.defaultPrevented) setFocused(false)
    }
    window.addEventListener('keydown', shortcut)
    return () => window.removeEventListener('keydown', shortcut)
  }, [isActive, activeDocumentId, selected, suggestionTarget, panelVisible, paneDocumentIds])
  function resizeSidebar(width:number) {
    const clamped = Math.max(300, Math.min(520, width))
    setSidebarWidth(clamped)
    try { localStorage.setItem('query-sidebar-width', String(clamped)) } catch { /* storage unavailable */ }
  }
  function showConnections() {
    setSidebar(true); setExplorerView('connections')
    requestAnimationFrame(() => document.getElementById('query-connections-tab')?.focus())
  }
  function saveSql() {
    const url = URL.createObjectURL(new Blob([sql], { type:'text/plain;charset=utf-8' }))
    const link = document.createElement('a'); link.href = url; link.download = currentDocument.name; link.click()
    updateDocument(activeDocumentId, { savedSql:sql })
    setTimeout(() => URL.revokeObjectURL(url), 1000)
  }

  return <section className={`query-studio${touch ? ' is-touch' : ''}${focused ? ' is-focused' : ''}`} aria-label="SQL query workspace">
    <div className="query-workspace-heading"><div><StudioIcon name="code" /><h2>Query workspace</h2><span className="query-workspace-subtitle">{engineLabel}</span></div><div><span className="query-execution-mode" title="Scripts require deployment permission and write-capable credentials">{canExecuteScripts ? 'SQL scripts' : 'Read-only access'}</span><button type="button" className="query-icon-button" aria-label={focused ? 'Exit focus mode' : 'Enter focus mode'} aria-pressed={focused} title="Focus mode · Escape to exit" onClick={() => setFocused(current => !current)}><StudioIcon name="expand" /></button></div></div>
    <div className={`query-workbench ${sidebar ? '' : 'sidebar-hidden'}`} style={sidebar ? ({ '--sidebar-width':`${sidebarWidth}px` } as CSSProperties) : undefined}>
      <nav className="query-activity-bar" aria-label="Query tools">
        <button type="button" className="query-activity-button" aria-label="Connections sidebar" aria-pressed={sidebar && explorerView === 'connections'} title="Connections" onClick={() => { setSidebar(!(sidebar && explorerView === 'connections')); setExplorerView('connections') }}><StudioIcon name="database" /></button>
        <button type="button" className="query-activity-button" aria-label="Database objects" aria-pressed={sidebar && explorerView === 'objects'} title="Database objects" onClick={() => { setSidebar(!(sidebar && explorerView === 'objects')); setExplorerView('objects') }}><StudioIcon name="objects" /></button>
        <button type="button" className="query-activity-button query-activity-bottom" aria-label="Toggle results panel" aria-pressed={panelVisible} title="Toggle results panel (Ctrl+J)" onClick={togglePanel}><StudioIcon name="panel" /></button>
      </nav>
      <QueryConnectionExplorer onDone={touch ? () => setSidebar(false) : undefined} hidden={!sidebar} targets={targets} selected={selected} onSelectionChange={setSelected} loading={targetsLoading} onReload={() => setTargetRefresh(v => v + 1)}
        defaultId={defaultConnection} preferenceError={accountError} onDefaultChange={id => setPreferences(current => ({ ...current, query:withDefaultConnection(current.query, session.workspaceId, id) }))}
        onExplore={setSuggestionTarget} metadataLoading={catalogLoading} metadataReady={!!metadata} metadataError={!!catalogError} onRefreshMetadata={() => setRefresh(v => v + 1)}
        databaseObjects={<>
          {catalogLoading && <p className="query-sidebar-hint" role="status">Loading database objects…</p>}
          {catalogError && <p className="query-catalog-error" role="alert">{catalogError} Refresh to retry.</p>}
          {metadata && <QueryObjectExplorer key={`${suggestionTarget}-${refresh}`} metadata={metadata} onInsert={text => getEditor()?.insert(text)} onOpenScript={openObjectScript} embedded
            initialTree={objectTrees[suggestionTarget]} onTreeChange={tree => setObjectTrees(current => ({ ...current, [suggestionTarget]:tree }))} />}
        </>}
        suggestionTarget={suggestionTarget} onBrowse={id => { setSuggestionTarget(id); setExplorerView('objects'); requestAnimationFrame(() => document.getElementById('query-objects-tab')?.focus()) }} view={explorerView} onViewChange={setExplorerView}>
        <div className="query-sidebar-title">Object explorer <button type="button" className="query-tool" aria-label="Refresh database metadata" title="Refresh database metadata" disabled={!catalogEngine || catalogLoading} onClick={() => setRefresh(v => v + 1)}>↻</button></div>
        <label className="query-suggestions-label">Suggestions database<select className="select" value={suggestionTarget} disabled={!targets.length} onChange={e => setSuggestionTarget(e.target.value)}>{!targets.length && <option value="">No connections</option>}{targets.map(target => <option key={target.id} value={target.id}>{connectionDescription(target)}</option>)}</select></label>
        {suggestionConnection?.connectionContext && <div className="query-schema-details"><strong>{suggestionConnection.connectionContext.database}</strong><span>{suggestionConnection.connectionContext.server}</span></div>}
        <p className="query-sidebar-hint">{touch ? 'Use + to insert an object.' : 'Schema for autocomplete only. Use + to insert an object.'}</p>
        {catalogLoading && <p className="query-sidebar-hint" role="status">Loading database objects…</p>}
        {catalogError && <p className="query-catalog-error" role="alert">{catalogError} Keyword suggestions remain available. Refresh to retry.</p>}
        {metadata && <QueryObjectExplorer key={`${suggestionTarget}-${refresh}`} metadata={metadata} onInsert={text => getEditor()?.insert(text)} onOpenScript={openObjectScript} />}
      </QueryConnectionExplorer>
      {sidebar && <span className="query-sidebar-resize" role="separator" tabIndex={0} aria-label="Resize object explorer" aria-orientation="vertical" aria-valuenow={sidebarWidth} aria-valuemin={300} aria-valuemax={520}
        onPointerDown={e => { sidebarResize.current = { x:e.clientX, width:sidebarWidth }; e.currentTarget.setPointerCapture(e.pointerId) }}
        onPointerMove={e => { if (sidebarResize.current) resizeSidebar(sidebarResize.current.width + e.clientX - sidebarResize.current.x) }}
        onPointerUp={() => { sidebarResize.current = undefined }} onLostPointerCapture={() => { sidebarResize.current = undefined }}
        onKeyDown={e => { if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') { e.preventDefault(); resizeSidebar(sidebarWidth + (e.key === 'ArrowLeft' ? -10 : 10)) } }} />}
      <div className={`query-main${results.length ? ' has-results' : ''}`}>
        <div className="query-document-strip">
          <div className="query-document-tabs" role="tablist" aria-label="SQL documents">{documents.map((document, index) => <div key={document.id} className={`query-document-item${document.id === activeDocumentId ? ' active' : paneDocumentIds.includes(document.id) ? ' is-visible' : ''}`}>
            <button ref={element => { documentTabs.current[index] = element }} type="button" role="tab" className="query-document-tab" id={`tab-${document.id}`} aria-selected={document.id === activeDocumentId} aria-controls={`query-document-panel-${document.id}`} tabIndex={document.id === activeDocumentId ? 0 : -1} onClick={() => selectDocument(document.id)} onKeyDown={event => handleDocumentKey(event, index)}><span className="query-sql-icon" aria-hidden="true">SQL</span>{document.name}{isDirty(document) && <span className="query-document-dirty" aria-label="Unsaved changes">●</span>}{document.loading && <span className="query-tab-running" aria-label="Executing">◌</span>}</button>
            <button type="button" className="query-document-close" disabled={document.loading} aria-label={`Close ${document.name}`} title={document.loading ? 'Query is executing' : `Close ${document.name}`} onClick={() => closeDocument(document.id)}><StudioIcon name="close" /></button>
          </div>)}</div>
          <button type="button" className="query-icon-button query-split-documents" aria-label="Show tabs side by side" aria-pressed={paneDocumentIds.length > 1} title={paneDocumentIds.length > 1 ? "Return to one pane" : "Show SQL tabs side by side"} onClick={toggleSplit}><StudioIcon name="split" /></button>
          <button type="button" className="query-icon-button query-new-document" aria-label="New SQL query" title="New SQL query (Ctrl+Alt+N)" onClick={() => addDocument()}><StudioIcon name="plus" /></button>
        </div>
        <div className={`query-command-bar${toolsOpen ? ' expanded' : ''}`}>
          <button type="button" className="query-run" disabled={!canQuery || !!executionIssue(currentDocument) || selected.length < (compareMode ? 2 : 1) || !sql.trim() || loading} onClick={() => void run()} title={compareMode ? 'Run the same SELECT on at least two connections (Ctrl+Enter / F5)' : 'Run selection or entire query (Ctrl+Enter / F5)'}>{loading ? 'Executing…' : compareMode ? position.selected ? '▶ Compare selection' : '▶ Run comparison' : position.selected ? '▶ Run selection' : '▶ Run query'}<kbd>F5</kbd></button>
          <button type="button" className="query-tool query-cancel" disabled={!loading} onClick={() => running.current.get(activeDocumentId)?.abort()} title="Cancel execution on all connections for this SQL document"><span aria-hidden="true">■</span> Cancel query</button>
          {touch && <button type="button" className="query-tool query-tools-toggle" aria-expanded={toolsOpen} onClick={() => setToolsOpen(open => !open)}>{toolsOpen ? 'Fewer tools' : 'More tools'}</button>}
          <button type="button" className="query-tool" aria-pressed={compareMode} disabled={loading || (!compareMode && engine === 'mixed')} onClick={() => { updateDocument(activeDocumentId, { compareMode:!compareMode, output:compareMode ? 'results' : 'compare', panelVisible:true, ...(!compareMode ? { editorShare:25 } : {}) }) }} title="Compare a single SELECT across connections with a row and cell diff">Compare mode</button>
          <span className="query-command-divider" />
          <button type="button" className="query-tool" aria-pressed={sidebar} aria-controls="query-explorer" onClick={() => setSidebar(current => !current)} title="Toggle connections and objects">Explorer</button>
          <button type="button" className="query-tool" disabled={!sql.trim() || engine === 'mixed'} onClick={() => getEditor()?.format()} title="Format selection or entire query (Shift+Alt+F)">Format SQL</button>
          <button type="button" className="query-tool" onClick={() => getEditor()?.find()} title="Find in query (Ctrl+F)">Find</button>
          <button type="button" className="query-tool" aria-pressed={wordWrap} onClick={() => setWordWrap(current => !current)}>Word wrap</button>
          <button type="button" className="query-tool" disabled={!sql.trim()} onClick={saveSql}>Save SQL</button>
          <SavedQueries sql={sql} parameters={currentDocument.parameters} onOpen={(value,parameters) => addDocument(value,parameters)} onInsert={(value,parameters)=>{
            const existing=currentDocument.parameters
            const conflicting=parameters.some(p=>existing.some(e=>e.name.toLowerCase()===p.name.toLowerCase() && (e.name!==p.name || e.type!==p.type || e.required!==p.required || e.identifier!==p.identifier)))
            if(conflicting){updateDocument(activeDocumentId,{error:'Snippet parameter definitions conflict with this tab. Rename them or open the snippet as a query.',output:'messages',panelVisible:true});return}
            updateDocument(activeDocumentId,{parameters:[...existing,...parameters.filter(p=>!existing.some(e=>e.name.toLowerCase()===p.name.toLowerCase()))]})
            getEditor()?.insert(value)
          }}/>
          <label className="query-history-toggle" title="Save my last 100 queries without result rows"><input type="checkbox" checked={rememberQueries} onChange={e=>setRememberQueries(e.target.checked)}/>Keep SQL history</label>
        </div>
        <div className={`query-document-panes${paneDocumentIds.length > 1 ? ' is-split' : ''}`} ref={paneArea} style={{ '--pane-share':`${paneShare}%` } as CSSProperties}>
          {paneDocumentIds.map((id, index) => {
            const document = documents.find(document => document.id === id)!
            return <div className="query-pane-slot" key={index}>
              <QueryDocumentPane touch={touch} document={document} documents={documents} targets={targets} targetsLoading={targetsLoading} targetsError={targetsError || executionIssue(document)}
                metadata={source?.targetId === document.suggestionTarget && source.revision === refresh ? source.metadata : undefined}
                wordWrap={wordWrap} active={id === activeDocumentId} models={editorModels.current} onUpdate={updateDocument}
                onActivate={setActiveDocumentId} onRun={id => void run(id)} onOpenScript={openComparisonScript} onEditor={registerEditor} onShowConnections={id => { setActiveDocumentId(id); showConnections() }} />
              {index === 0 && paneDocumentIds.length > 1 && <div className="query-document-resize" role="separator" tabIndex={0} aria-label="Resize query panes" aria-orientation="vertical" aria-valuemin={25} aria-valuemax={75} aria-valuenow={paneShare}
                onPointerDown={event => { paneResize.current = true; event.currentTarget.setPointerCapture(event.pointerId) }}
                onPointerMove={event => { const bounds = paneArea.current?.getBoundingClientRect(); if (paneResize.current && bounds) setPaneShare(Math.max(25, Math.min(75, Math.round((event.clientX - bounds.left) / bounds.width * 100)))) }}
                onPointerUp={() => { paneResize.current = false }} onLostPointerCapture={() => { paneResize.current = false }}
                onKeyDown={event => { if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') { event.preventDefault(); setPaneShare(current => Math.max(25, Math.min(75, current + (event.key === 'ArrowLeft' ? -5 : 5)))) } }} />}
            </div>
          })}
        </div>
      </div>
    </div>
    <div className="query-editor-status"><span className="query-status-connection"><span className={loading ? 'query-status-busy' : 'query-status-dot'} aria-hidden="true">●</span>{loading ? 'Executing query' : selected.length ? `${selected.length} connection${selected.length === 1 ? '' : 's'} selected` : 'No execution connection'}<span className="query-status-hint">Ctrl+Enter run{position.selected ? ' selection' : ''}</span></span><span>Ln {position.line}, Col {position.column}<span className="query-status-language">UTF-8</span><span className="query-status-language">{engine === 'sqlserver' ? 'T-SQL' : engineLabel}</span><button type="button" aria-pressed={panelVisible} onClick={togglePanel} title="Toggle results panel (Ctrl+J)">Results panel</button></span></div>
  </section>
}
