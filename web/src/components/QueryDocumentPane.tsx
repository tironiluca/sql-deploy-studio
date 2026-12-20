import { lazy, Suspense, type CSSProperties, type KeyboardEvent, useRef } from 'react'
import type { Target, QueryResult } from '../api'
import type { QueryDocument } from '../sql/queryDocument'
import { additionalQueryMessages } from '../sql/queryMessages'
import { selectedEngine, engineNames } from '../connections'
import type { QueryEditorHandle, QueryEditorModels, QueryMetadata } from './QueryEditor'
import QueryExecutionResults from './QueryExecutionResults'
import QueryBatchOutcomes from './QueryBatchOutcomes'
import QueryComparisonResults from './QueryComparisonResults'
import QueryParameters from './QueryParameters'
import { ConnectionLabel, headerStyle } from './ConnectionContext'
import { connectionDescription } from './QueryConnectionExplorer'
import StudioIcon from './QueryStudioIcon'

const TouchQueryEditor = lazy(() => import('./TouchQueryEditor'))
const DesktopQueryEditor = lazy(() => import('./QueryEditor'))
function returnedRows(result?:QueryResult) { return result?.resultSets?.reduce((total, set) => total + set.rowCount, 0) ?? result?.rowCount ?? 0 }
function resultTruncated(result?:QueryResult) { return result?.resultSets?.some(set => set.truncated) ?? result?.truncated ?? false }

type Props = {
  document:QueryDocument, documents:QueryDocument[], targets:Target[], targetsLoading:boolean, targetsError:string,
  touch:boolean, metadata?:QueryMetadata, wordWrap:boolean, active:boolean, models:QueryEditorModels,
  onUpdate:(id:string, patch:Partial<QueryDocument>) => void,
  onActivate:(id:string) => void, onRun:(id:string) => void, onOpenScript:(script:string, targetId:string) => void,
  onEditor:(id:string, editor:QueryEditorHandle | null) => void, onShowConnections:(id:string) => void,
}

export default function QueryDocumentPane({ touch, document, documents, targets, targetsLoading, targetsError, metadata, wordWrap, active, models, onUpdate, onActivate, onRun, onOpenScript, onEditor, onShowConnections }:Props) {
  const { selected, suggestionTarget, results, activeTarget, output, error, editorError, loading, cancelled, elapsed, runInfo, compareMode, sql, panelVisible, editorShare, comparisonExpanded } = document
  const QueryEditor = touch ? TouchQueryEditor : DesktopQueryEditor
  const editor = useRef<QueryEditorHandle | null>(null)
  const splitArea = useRef<HTMLDivElement>(null)
  const panelResize = useRef(false)
  const resultTabRefs = useRef<Array<HTMLButtonElement | null>>([])
  const suggestionConnection = targets.find(target => target.id === suggestionTarget)
  const selectedConnections = targets.filter(target => selected.includes(target.id))
  const engine = selectedEngine(selectedConnections)
  const activeIndex = Math.max(0, results.findIndex(result => result.targetId === activeTarget))
  const activeResult = results[activeIndex]
  const failures = results.filter(result => result.error).length
  const setActiveTarget = (activeTarget:string) => onUpdate(document.id, { activeTarget })
  const setOutput = (output:QueryDocument['output']) => onUpdate(document.id, { output })
  const batchCount = document.batchEvents.length
  const successfulBatches = document.batchEvents.filter(event => event.batch.succeeded).length
  const batchSummary = !loading && batchCount > 0 && output !== 'messages' && <button type="button" className="query-tool query-batch-summary" onClick={() => setOutput('messages')}>Batch outcomes: {successfulBatches} succeeded, {batchCount - successfulBatches} failed · View SQL lines</button>
  const setPanelVisible = (panelVisible:boolean) => onUpdate(document.id, { panelVisible })
  const setEditorShare = (editorShare:number) => onUpdate(document.id, { editorShare })
  function handleResultTabKeyDown(event:KeyboardEvent<HTMLButtonElement>, index:number) {
    let next:number
    switch (event.key) {
      case 'ArrowLeft': next = (index - 1 + results.length) % results.length; break
      case 'ArrowRight': next = (index + 1) % results.length; break
      case 'Home': next = 0; break
      case 'End': next = results.length - 1; break
      default: return
    }
    event.preventDefault(); onUpdate(document.id, { activeTarget:results[next].targetId }); resultTabRefs.current[next]?.focus()
  }
  return <section className={`query-document-pane${active ? ' is-active' : ''}`} aria-label={document.name} onPointerDownCapture={() => onActivate(document.id)} onFocusCapture={() => onActivate(document.id)}>
    <div className="query-execution-connections" role="region" aria-label="Query execution connections">
      <div><span className="query-execution-label">{compareMode ? 'Compare on' : 'Run on'}</span><strong title={selectedConnections.map(connectionDescription).join('\n')}>{targetsLoading ? 'Loading connections…' : selectedConnections.length ? selectedConnections.map(target => target.name).join(', ') : 'Choose a connection'}</strong><span>{selected.length} selected{compareMode && selected.length < 2 ? ' · Choose at least 2' : ''}</span></div>
      <button type="button" className="query-tool" onClick={() => onShowConnections(document.id)}>Change connections</button>
    </div>
    <div className="query-breadcrumbs"><span>{document.name}</span><span aria-hidden="true">›</span><span className="query-document-context" title={suggestionConnection ? connectionDescription(suggestionConnection) : undefined}>{engine === 'sqlserver' ? touch ? 'T-SQL · Touch editor' : 'Autocomplete: ' + (suggestionConnection?.connectionContext?.database ?? suggestionConnection?.name ?? 'No connection') : engine === 'mixed' ? 'Multiple engines' : engineNames[engine] + (compareMode ? ' · Read-only SELECT' : ' · Native SQL can commit changes. ReadWrite profile required.')}</span>
      {(engine !== 'mixed' || document.parameters.length > 0) && <QueryParameters key={document.id} definitions={document.parameters} values={document.parameterValues} disabled={loading}
        onDefinitions={parameters=>onUpdate(document.id,{parameters})} onValues={parameterValues=>onUpdate(document.id,{parameterValues})}/>}
    </div>
    {targetsError && <p className="query-inline-error" role="alert">{targetsError}</p>}
    <div className={`query-split-area${panelVisible ? '' : ' panel-hidden'}${panelVisible && output === 'compare' && comparisonExpanded ? ' comparison-expanded' : ''}`} ref={splitArea} style={{ '--editor-share':`${editorShare}%` } as CSSProperties}>
    <div className="query-editor-resize" id={`query-document-panel-${document.id}`} role="tabpanel" aria-labelledby={`tab-${document.id}`}>
      <Suspense fallback={<div className="query-editor-loading">Loading SQL editor…</div>}><QueryEditor key={touch ? document.id : undefined} range={document.position.range} engine={engine} ref={handle => { editor.current = handle; onEditor(document.id, handle) }} models={models} documentId={document.id} openDocumentIds={documents.map(document => document.id)} initialValue={sql} onChange={sql => onUpdate(document.id, { sql })} onRun={() => onRun(document.id)} metadata={metadata?.engine === engine ? metadata : undefined} onError={editorError => onUpdate(document.id, { editorError })} wordWrap={wordWrap} onPosition={(line, column, selected, range) => onUpdate(document.id, { position:{ line, column, selected, range } })} /></Suspense>
    </div>
    {editorError && <p className="query-inline-error" role="alert">{editorError}</p>}
    {panelVisible && <><div className="query-panel-resize" role="separator" tabIndex={0} aria-label="Resize results panel" aria-orientation="horizontal" aria-valuemin={20} aria-valuemax={80} aria-valuenow={editorShare}
      onPointerDown={event => { panelResize.current = true; event.currentTarget.setPointerCapture(event.pointerId) }}
      onPointerMove={event => { const bounds = splitArea.current?.getBoundingClientRect(); if (panelResize.current && bounds) setEditorShare(Math.max(20, Math.min(80, Math.round((event.clientY - bounds.top) / bounds.height * 100)))) }}
      onPointerUp={() => { panelResize.current = false }} onLostPointerCapture={() => { panelResize.current = false }}
      onKeyDown={event => { if (event.key === 'ArrowUp' || event.key === 'ArrowDown') { event.preventDefault(); setEditorShare(Math.max(20, Math.min(80, editorShare + (event.key === 'ArrowUp' ? -5 : 5)))) } }} />
    <div className="query-results-pane" aria-label="Query output">
    <div className="query-output-heading">
      <div className="query-output-switch" role="group" aria-label="Output view">
        {(compareMode || runInfo?.compare) && <button type="button" className={output === 'compare' ? 'active' : ''} aria-pressed={output === 'compare'} onClick={() => setOutput('compare')}>Compare</button>}
        <button type="button" className={output === 'results' ? 'active' : ''} aria-pressed={output === 'results'} onClick={() => setOutput('results')}>Results{results.length ? ` (${results.length})` : ''}</button>
        <button type="button" className={output === 'messages' ? 'active' : ''} aria-pressed={output === 'messages'} onClick={() => setOutput('messages')}>Messages{failures ? ` (${failures} failed)` : ''}</button>
      </div>
      <span className="query-duration" role="status">{loading ? 'Executing query…' : elapsed !== undefined ? `${(elapsed / 1000).toFixed(2)} s · ${cancelled ? 'Cancelled' : failures || error ? 'Completed with errors' : 'Completed'}` : 'Ready'}</span>
      {output === 'compare' && <button type="button" className="query-icon-button" aria-label={comparisonExpanded ? 'Show SQL editor' : 'Expand comparison'} aria-pressed={comparisonExpanded} title={comparisonExpanded ? 'Show SQL editor' : 'Expand comparison'} onClick={() => { onUpdate(document.id, { comparisonExpanded:!comparisonExpanded }); if (comparisonExpanded) requestAnimationFrame(() => editor.current?.focus()) }}><StudioIcon name="expand" /></button>}
      <button type="button" className="query-icon-button" aria-label="Hide results panel" title="Hide results panel (Ctrl+J)" onClick={() => setPanelVisible(false)}><StudioIcon name="close" /></button>
    </div>
    {error && <p className="query-inline-error" role="alert">{error}</p>}
    {loading && <div className="query-running query-batch-running" role="status"><span className="operation-loader-spinner" />Running on {runInfo?.count} connection{runInfo?.count === 1 ? '' : 's'}… {document.batchEvents.length} batches finished.</div>}
    {!loading && output === 'compare' && <QueryComparisonResults key={document.id} results={runInfo?.compare ? results : []} options={document.comparison} sql={runInfo?.sql ?? ''} onOpenScript={onOpenScript} onChange={patch => onUpdate(document.id, { comparison:{ ...document.comparison, ...patch } })} />}
    {!loading && output === 'results' && <>
      {!!results.length && <div className="query-result-tabs" role="tablist" aria-label="Query result connections">{results.map((item, index) => <button key={item.targetId} ref={element => { resultTabRefs.current[index] = element }} style={headerStyle(item.connectionContext?.headerColor)} type="button" className={`query-result-tab ${index === activeIndex ? 'active' : ''}`} role="tab" id={`query-result-tab-${document.id}-${index}`} aria-selected={index === activeIndex} aria-controls={`query-result-panel-${document.id}-${index}`} tabIndex={index === activeIndex ? 0 : -1} onClick={() => setActiveTarget(item.targetId)} onKeyDown={event => handleResultTabKeyDown(event, index)}><span className={item.error ? 'query-result-failed' : 'query-result-ok'} aria-hidden="true">{item.error ? '!' : '●'}</span><ConnectionLabel name={item.targetName} context={item.connectionContext}/><span className="query-result-count">{item.result ? returnedRows(item.result).toLocaleString() : 'Error'}</span></button>)}</div>}
      {activeResult ? <section role="tabpanel" id={`query-result-panel-${document.id}-${activeIndex}`} aria-labelledby={`query-result-tab-${document.id}-${activeIndex}`}>
        {activeResult.error && <p className="query-inline-error">{activeResult.error}</p>}
        {activeResult.result && <QueryExecutionResults key={`${document.id}-${activeResult.targetId}`} result={activeResult.result} targetId={activeResult.targetId} targetName={activeResult.targetName} sql={runInfo?.sql ?? ''} footerAction={batchSummary} />}
      </section> : !error && <div className="query-results-empty"><span className="query-empty-icon" aria-hidden="true"><StudioIcon name="objects" /></span><h3>Ready when you are</h3><p>Run a query to see results here.</p><span><kbd>Ctrl</kbd> + <kbd>Enter</kbd><span className="query-empty-shortcut">Run query</span><kbd>Ctrl</kbd> + <kbd>Space</kbd><span className="query-empty-shortcut">Suggestions</span></span></div>}
    </>}
    {batchSummary && (output !== 'results' || !activeResult?.result) && <div className="query-grid-footer query-outcome-footer">{batchSummary}</div>}
    {(loading || output === 'messages') && <div className="query-messages" role="log" aria-label="Query execution messages">
      {!runInfo && <p>No queries executed yet.</p>}
      {cancelled && <p>Query cancelled. Completed results and batch outcomes are retained. Work already committed is retained; unfinished transactions are rolled back when the connection closes.</p>}
      {runInfo && <div className="query-message-run-summary"><p>Started at {runInfo.started} · {runInfo.count} connection{runInfo.count === 1 ? '' : 's'}</p>{results.map(item => <p key={item.targetId} className={item.error ? 'error-message' : 'query-result-ok'}>{item.targetName}: {item.error ?? `${returnedRows(item.result)} rows returned${resultTruncated(item.result) ? ' (result limit reached)' : ''}.`}{item.result?.recordsAffected != null && ` ${item.result.recordsAffected} rows affected.`}</p>)}</div>}
      {document.batchEvents.length > 0 && <QueryBatchOutcomes events={document.batchEvents} lineOffset={runInfo?.lineOffset ?? 0} />}
      {results.map(item => {
        const messages = additionalQueryMessages(item.result, document.batchEvents.filter(event => event.targetId === item.targetId).map(event => event.batch))
        return messages.length > 0 && <details key={item.targetId} className="query-additional-output" open><summary>{item.targetName} · {messages.length} additional message{messages.length === 1 ? '' : 's'}</summary><pre>{messages.join('\n')}</pre></details>
      })}
      {runInfo && <details><summary>Executed SQL</summary><pre>{runInfo.sql}</pre></details>}
      <p className="hint">Run T-SQL statements, procedures, transactions, and GO-separated scripts. Scripts require deployment permission and write-capable credentials. Include COMMIT or ROLLBACK in the same run; unfinished transactions are rolled back.</p>
    </div>}
    </div></>}
    </div>
  </section>
}
