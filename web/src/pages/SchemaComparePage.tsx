import { useEffect, useMemo, useRef, useState, type CSSProperties, type KeyboardEvent } from 'react'
import * as api from '../api'
import { useSqlPreferences } from '../sql/preferences'
import { engineNames } from '../connections'
import { schemaTypesFor, schemaObjectTypes as objectTypes } from '../schemaObjectTypes'
import OperationLoader from '../components/OperationLoader'
import MigrationDraftEditor from '../components/MigrationDraftEditor'
import ColumnOrderPanel from '../components/schemaCompare/ColumnOrderPanel'
import ConstraintNamesPanel, { type AdjustmentOutput } from '../components/schemaCompare/ConstraintNamesPanel'
import DiffPane from '../components/schemaCompare/DiffPane'
import OptionsPanel from '../components/schemaCompare/OptionsPanel'
import ResultsGrid from '../components/schemaCompare/ResultsGrid'
import UpdateScriptPanel from '../components/schemaCompare/UpdateScriptPanel'
import { Icon, Splitter, type IconName } from '../components/schemaCompare/primitives'
import { errorMessage } from '../errors'
import { downloadFile } from '../sql/results'
import {
  actionFor, filterObjects, groupObjects, isScriptable as scriptable, plural, renameCandidates, renameKey, statusLabel, statusOrder, summarizeSelection,
  type GroupBy, type ObjectStatus,
} from '../components/schemaCompare/model'

type DockTab = 'script' | 'migration' | 'names' | 'order'

// Source/destination selects encode either kind of endpoint as one string
// value ("target:<id>" or "snapshot:<id>") so a plain <select> can list both.
function parseEndpoint(value: string): api.SchemaEndpoint {
  if (value.startsWith('target:')) return { targetId: value.slice(7) }
  if (value.startsWith('snapshot:')) return { snapshotId: value.slice(9) }
  return {}
}

// A picker value naming a connection or snapshot that has since been deleted goes back to "Choose…".
const stillListed = (value: string, prefix: string, items: { id: string }[]) =>
  !value.startsWith(prefix) || items.some(item => value === `${prefix}${item.id}`) ? value : ''

const defaultShown: Record<ObjectStatus, boolean> = { Different:true, SourceOnly:true, DestinationOnly:true, Identical:false }
const clampHeight = (ratio: number, min: number, max: number) => Math.min(max, Math.max(min, Math.round(window.innerHeight * ratio)))

// Lets the Snapshots page open this one with a snapshot as the source; a new `nonce` re-applies it.
export type SchemaComparePreselect = { snapshotId: string, nonce: number }

// The page stays mounted while another page is open, so the comparison, selection, filters and open panels survive a tab change.
export default function SchemaComparePage({ isActive = true, preselect, onOpenDeploy, onOpenQuery }: { isActive?: boolean, preselect?: SchemaComparePreselect, onOpenDeploy?: (versions: string[]) => void, onOpenQuery?: (sql: string, targetId?: string) => void } = {}) {
  const [targets, setTargets] = useState<api.Target[]>([])
  const [snapshots, setSnapshots] = useState<api.SchemaSnapshotSummary[]>([])
  const [sourceValue, setSourceValue] = useState('')
  const [destinationValue, setDestinationValue] = useState('')
  const [result, setResult] = useState<api.SchemaCompareResult>()
  const [selectedKey, setSelectedKey] = useState('')
  const [selectedKeys, setSelectedKeys] = useState<string[]>([])
  const [includeDrops, setIncludeDrops] = useState(false)
  const [shown, setShown] = useState(defaultShown)
  const [search, setSearch] = useState('')
  const [groupBy, setGroupBy] = useState<GroupBy>('type')
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(new Set())
  const [script, setScript] = useState<{ text: string, summary: ReturnType<typeof summarizeSelection>, settings: string, issues: api.ScriptIssue[] }>()
  const [loading, setLoading] = useState(false)
  const [building, setBuilding] = useState(false)
  const [exporting, setExporting] = useState(false)
  const [draft, setDraft] = useState<api.SchemaMigrationDraft>()
  const [draftBusy, setDraftBusy] = useState(false)
  const [error, setError] = useState('')
  const [nameOverrides, setNameOverrides] = useState<api.SchemaCompareNameOverride[]>([])
  const [nameBusy, setNameBusy] = useState(false)
  const [renameNames, setRenameNames] = useState<Record<string, string>>({})
  const [renameScripts, setRenameScripts] = useState<{ table: string, scripts: api.ConstraintRenameScripts }>()
  const [adjustmentSide, setAdjustmentSide] = useState<'Source' | 'Destination'>('Destination')
  const [adjustmentBusy, setAdjustmentBusy] = useState(false)
  const [adjustmentOutput, setAdjustmentOutput] = useState<AdjustmentOutput>()
  const [comparedEndpoints, setComparedEndpoints] = useState<{ source: string, destination: string, settings: string }>()
  const [optionsOpen, setOptionsOpen] = useState(false)
  const [dockTab, setDockTab] = useState<DockTab | null>(null)
  const [gridHeight, setGridHeight] = useState(() => clampHeight(0.34, 200, 380))
  const [dockHeight, setDockHeight] = useState(() => clampHeight(0.22, 160, 260))
  const { preferences, setPreferences } = useSqlPreferences()
  function endpointEngine(value: string) {
    const { targetId, snapshotId } = parseEndpoint(value)
    return (targetId ? targets.find(t => t.id === targetId) : snapshots.find(s => s.id === snapshotId))?.engine ?? 'sqlserver'
  }
  const engine = endpointEngine(sourceValue || destinationValue)
  const mismatch = !!sourceValue && !!destinationValue && engine !== endpointEngine(destinationValue)
  const types = schemaTypesFor(engine).map(([type]) => type).filter(type => preferences.schemaCompare.includedObjectTypes.includes(type))
  const options = preferences.schemaCompare.options

  function setOptions(update: (current: api.SchemaCompareOptions) => api.SchemaCompareOptions) {
    setPreferences(current => ({
      ...current,
      schemaCompare: { ...current.schemaCompare, options: update(current.schemaCompare.options) },
    }))
  }

  function setIncludedObjectTypes(update: (current: string[]) => string[]) {
    setPreferences(current => {
      const included = new Set(update(current.schemaCompare.includedObjectTypes))
      // Preserve the canonical API/display order and discard stale types.
      const includedObjectTypes = objectTypes.map(([value]) => value).filter(value => included.has(value))
      return { ...current, schemaCompare: { ...current.schemaCompare, includedObjectTypes } }
    })
  }

  // Connections, snapshots and ignored names change on other pages, so they are read again each time this page comes back.
  // Only the first load picks default endpoints; later loads leave the user's choice alone unless it was deleted meanwhile.
  const defaultsApplied = useRef(false)
  useEffect(() => {
    if (!isActive) return
    let live = true
    api.listTargets().then(items => {
      if (!live) return
      const first = !defaultsApplied.current
      defaultsApplied.current = true
      setTargets(items)
      setSourceValue(value => first ? value || (items[0] ? `target:${items[0].id}` : '') : stillListed(value, 'target:', items))
      setDestinationValue(value => first ? value || (items[1] ? `target:${items[1].id}` : '') : stillListed(value, 'target:', items))
    }).catch(() => {})
    api.listSchemaSnapshots().then(items => {
      if (!live) return
      setSnapshots(items)
      setSourceValue(value => stillListed(value, 'snapshot:', items))
      setDestinationValue(value => stillListed(value, 'snapshot:', items))
    }).catch(() => {})
    api.listSchemaCompareNameOverrides().then(items => { if (live) setNameOverrides(items) }).catch(() => {})
    return () => { live = false }
  }, [isActive])
  useEffect(() => { if (preselect) setSourceValue(`snapshot:${preselect.snapshotId}`) }, [preselect])
  useEffect(() => { setCollapsed(new Set()) }, [groupBy])

  const included = useMemo(() => new Set(selectedKeys), [selectedKeys])
  const allObjects = result?.objects ?? []
  const visibleObjects = useMemo(() => filterObjects(allObjects, shown, search), [result, shown, search])
  const groups = useMemo(() => groupObjects(visibleObjects, groupBy, included, includeDrops), [visibleObjects, groupBy, included, includeDrops])
  const statusCounts = useMemo(() => statusOrder.map(status => [status, allObjects.filter(item => item.status === status).length] as const), [result])
  const changeCount = allObjects.filter(item => item.status !== 'Identical').length
  const selected = allObjects.find(item => item.key === selectedKey)
  // How the script is written does not change the comparison, so it only makes a built script out of date.
  const comparisonSettings = JSON.stringify({ types, options: { ...options, blockOnPossibleDataLoss: undefined } })
  const scriptSettings = JSON.stringify({ includeDrops, blockOnPossibleDataLoss: !!options.blockOnPossibleDataLoss })
  const endpointsAreCurrent = comparedEndpoints?.source === sourceValue && comparedEndpoints?.destination === destinationValue
  const comparisonIsCurrent = endpointsAreCurrent && comparedEndpoints?.settings === comparisonSettings
  const scriptSettingsAreCurrent = !script || script.settings === scriptSettings
  const adjustmentTables = allObjects.filter(item => included.has(item.key) && item.type === 'Table')
  const renameTables = adjustmentTables.filter(item => item.renameMismatches?.length)
  const reorderTables = adjustmentTables.filter(item => item.columnOrderMismatch?.canReorder)
  const renameCount = renameTables.reduce((sum, item) => sum + (item.renameMismatches?.length || 0), 0)
  const proposalTables = allObjects.filter(item => renameCandidates(item).length && (included.has(item.key) || selectedKey === item.key))
  const renamePairs = allObjects.reduce((sum, item) => sum + renameCandidates(item).length, 0)
  const orderTables = allObjects.filter(item => item.columnOrderMismatch)
  const liveSummary = useMemo(() => summarizeSelection(allObjects, selectedKeys, includeDrops), [result, selectedKeys, includeDrops])
  const droppableCount = allObjects.filter(item => item.status === 'DestinationOnly').length
  const sourceLabel = result?.sourceLabel ?? ''
  const destinationLabel = result?.destinationLabel ?? ''
  const operationMessage = loading
    ? 'Comparing schemas. Large databases can take a while to inspect.'
    : building
      ? 'Building the schema update script.'
      : exporting
        ? 'Exporting the comparison. Both databases are read again.'
        : ''
  const isWorking = loading || building || exporting || nameBusy || adjustmentBusy || draftBusy
  const canCompare = !mismatch && !isWorking && types.length > 0 && !!sourceValue && !!destinationValue && sourceValue !== destinationValue
  const scriptSelection = selectedKeys.length

  const dockTabs: { id: DockTab, label: string, icon: IconName, badge?: number }[] = [
    { id: 'script', label: 'Update script', icon: 'script' },
    ...(draft ? [{ id: 'migration' as const, label: 'Migration draft', icon: 'migration' as const }] : []),
    ...(renamePairs ? [{ id: 'names' as const, label: 'Constraint names', icon: 'rename' as const, badge: renamePairs }] : []),
    ...(orderTables.length ? [{ id: 'order' as const, label: 'Column order', icon: 'order' as const, badge: orderTables.length }] : []),
  ]
  const activeTab = dockTab && (dockTabs.find(tab => tab.id === dockTab)?.id ?? 'script')

  // keepSelection re-runs the same comparison after the ignored names change,
  // leaving the user on the object they were reviewing (and the objects they
  // had ticked) instead of resetting the whole workspace.
  async function compare(keepSelection = false, endpoints?: { source: string, destination: string }) {
    const source = endpoints?.source ?? sourceValue; const destination = endpoints?.destination ?? destinationValue
    if (!source || !destination || source === destination) return
    const previousKey = selectedKey; const previousKeys = selectedKeys
    setLoading(true); setError(''); setScript(undefined); setDraft(undefined)
    setAdjustmentOutput(undefined)
    if (!keepSelection) { setResult(undefined); setSelectedKey(''); setSelectedKeys([]); setRenameScripts(undefined); setRenameNames({}) }
    try {
      const comparison = await api.compareSchemas(parseEndpoint(source), parseEndpoint(destination), types, options)
      setResult(comparison)
      setComparedEndpoints({ source, destination, settings: comparisonSettings })
      const changes = comparison.objects.filter(item => item.status !== 'Identical')
      if (keepSelection) {
        setSelectedKey(changes.some(item => item.key === previousKey) ? previousKey : changes[0]?.key || '')
        setSelectedKeys(previousKeys.filter(key => comparison.objects.some(item => item.key === key && scriptable(item, includeDrops))))
      } else {
        setSelectedKey(changes[0]?.key || '')
        setSelectedKeys(comparison.objects.filter(item => item.canGenerateUpdate || item.renameMismatches?.length || item.columnOrderMismatch?.canReorder).map(item => item.key))
      }
    } catch (exception) { setError(errorMessage(exception, 'Schema compare failed.')) }
    finally { setLoading(false) }
  }

  // Swapping reads the same two databases the other way round, so an up to
  // date comparison is refreshed straight away; otherwise only the pickers move.
  function swapEndpoints() {
    const swapped = { source: destinationValue, destination: sourceValue }
    setSourceValue(swapped.source); setDestinationValue(swapped.destination)
    if (result && comparisonIsCurrent) void compare(false, swapped)
  }

  // Marks the auto-generated names as insignificant for this table, then
  // compares again so the table drops out of the differences if that was
  // all that set it apart.
  async function ignoreNameMismatches(object: api.SchemaObject, mismatches: api.ConstraintNameMismatch[]) {
    setNameBusy(true); setError('')
    try {
      await api.createSchemaCompareNameOverrides(object.key, mismatches.flatMap(item => [item.sourceName, item.destinationName]))
      setNameOverrides(await api.listSchemaCompareNameOverrides())
    } catch (exception) { setError(errorMessage(exception, 'Could not ignore the constraint names.')); setNameBusy(false); return }
    setNameBusy(false)
    await compare(true)
  }

  const proposedName = (object: api.SchemaObject, mismatch: api.ConstraintNameMismatch) => renameNames[renameKey(object, mismatch)] ?? mismatch.suggestedName
  function editName(key: string, value: string) { setRenameNames(current => ({ ...current, [key]: value })); setAdjustmentOutput(undefined); setRenameScripts(undefined) }
  function useSuggestedNames() { setRenameNames({}); setAdjustmentOutput(undefined); setRenameScripts(undefined) }

  // The alternative to ignoring: build the scripts that give each pair the
  // chosen name on both databases. Nothing is executed - the user reviews and
  // runs them through the deployment process, then compares again.
  async function generateRenameScripts(object: api.SchemaObject) {
    if (!comparisonIsCurrent) return
    const mismatches = object.nameMismatches ?? []
    setNameBusy(true); setError('')
    try {
      const scripts = await api.buildConstraintRenameScripts(parseEndpoint(sourceValue), parseEndpoint(destinationValue), object.key,
        mismatches.map(item => ({ sourceName: item.sourceName, destinationName: item.destinationName, newName: proposedName(object, item) })))
      setAdjustmentOutput(undefined); setRenameScripts({ table: `${object.schema}.${object.name}`, scripts }); setDockTab('names')
    } catch (exception) { setError(errorMessage(exception, 'Could not build the rename scripts.')) }
    finally { setNameBusy(false) }
  }

  async function removeNameOverride(id: string) {
    setNameBusy(true); setError('')
    try {
      await api.deleteSchemaCompareNameOverride(id)
      setNameOverrides(await api.listSchemaCompareNameOverrides())
    } catch (exception) { setError(errorMessage(exception, 'Could not remove the ignored name.')); setNameBusy(false); return }
    setNameBusy(false)
    if (result) await compare(true)
  }

  async function generateAdjustment(action: 'rename-keys' | 'reorder-columns', objects: api.SchemaObject[]) {
    if (!comparisonIsCurrent || !objects.length) return
    setAdjustmentBusy(true); setError(''); setAdjustmentOutput(undefined); setRenameScripts(undefined)
    try {
      const renames = action === 'rename-keys' ? objects.flatMap(object => (object.renameMismatches || []).map(item => ({ objectKey: object.key,
        sourceName: item.sourceName, destinationName: item.destinationName, newName: proposedName(object, item) }))) : undefined
      const output = await api.buildSchemaAdjustmentScript(parseEndpoint(sourceValue), parseEndpoint(destinationValue), objects.map(item => item.key), adjustmentSide, action, renames)
      setAdjustmentOutput({ title: action === 'rename-keys' ? 'Key rename script' : 'Column reorder script', action, result: output })
      setDockTab(action === 'rename-keys' ? 'names' : 'order')
    } catch (exception) { setError(errorMessage(exception, 'Could not build the adjustment script.')) }
    finally { setAdjustmentBusy(false) }
  }

  function toggle(key: string, checked: boolean) { setSelectedKeys(current => checked ? [...new Set([...current, key])] : current.filter(value => value !== key)) }
  function toggleGroup(items: api.SchemaObject[], checked: boolean) {
    const keys = items.filter(item => scriptable(item, includeDrops)).map(item => item.key)
    setSelectedKeys(current => checked ? [...new Set([...current, ...keys])] : current.filter(key => !keys.includes(key)))
  }
  function toggleAll(checked: boolean) {
    const keys = visibleObjects.filter(item => scriptable(item, includeDrops)).map(item => item.key)
    setSelectedKeys(current => checked ? [...new Set([...current, ...keys])] : current.filter(key => !keys.includes(key)))
  }
  function toggleCollapse(id: string) { setCollapsed(current => { const next = new Set(current); if (next.has(id)) next.delete(id); else next.add(id); return next }) }

  async function buildScript() {
    if (!comparisonIsCurrent) return
    setBuilding(true); setError('')
    try {
      const built = await api.buildSchemaUpdateScript(parseEndpoint(sourceValue), parseEndpoint(destinationValue), selectedKeys, includeDrops, types, options)
      setScript({ text: built.script, summary: summarizeSelection(allObjects, selectedKeys, includeDrops), settings: scriptSettings, issues: built.issues ?? [] }); setDockTab('script')
    } catch (exception) { setError(errorMessage(exception, 'Could not build update script.')) }
    finally { setBuilding(false) }
  }
  // A file for diagnosing a compare away from the databases. The ticked objects decide the script in it; with nothing ticked it covers every change.
  async function exportComparison() {
    if (!comparisonIsCurrent) return
    setExporting(true); setError('')
    try {
      const file = await api.exportSchemaCompare(parseEndpoint(sourceValue), parseEndpoint(destinationValue), selectedKeys.length ? selectedKeys : undefined, includeDrops, types, options)
      downloadFile(file.fileName, file.blob)
    } catch (exception) { setError(errorMessage(exception, 'Could not export the comparison.')) }
    finally { setExporting(false) }
  }
  // The same selection as the update script, but as migration-file text with an Up and a Down block.
  async function buildDraft() {
    if (!comparisonIsCurrent) return
    setDraftBusy(true); setError(''); setDraft(undefined)
    try { setDraft(await api.buildSchemaMigration(parseEndpoint(sourceValue), parseEndpoint(destinationValue), selectedKeys, includeDrops, types, options)); setDockTab('migration') }
    catch (exception) { setError(errorMessage(exception, 'Could not build the migration draft.')) }
    finally { setDraftBusy(false) }
  }

  // Arrow keys move between the bottom panel's tabs, like any tab list.
  function moveDockTab(event: KeyboardEvent<HTMLDivElement>) {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return
    const ids = dockTabs.map(tab => tab.id); const current = Math.max(0, ids.indexOf(activeTab ?? ids[0]))
    const next = ids[event.key === 'Home' ? 0 : event.key === 'End' ? ids.length - 1 : (current + (event.key === 'ArrowRight' ? 1 : ids.length - 1)) % ids.length]
    event.preventDefault(); setDockTab(next); document.getElementById(`schema-dock-tab-${next}`)?.focus()
  }

  const noDifferences = !visibleObjects.length && !changeCount && !search.trim()
  const endpointOptions = <>
    <option value="">Choose…</option>
    <optgroup label="Connections">{targets.map(target => <option key={target.id} value={`target:${target.id}`}>{target.name}{target.engine && target.engine !== 'sqlserver' && ' · ' + engineNames[target.engine]}</option>)}</optgroup>
    {snapshots.length > 0 && <optgroup label="Snapshots">{snapshots.map(s => <option key={s.id} value={`snapshot:${s.id}`}>{s.sourceTargetName}{s.engine && s.engine !== 'sqlserver' && ' · ' + engineNames[s.engine]} · {s.environment}{s.description ? ` — ${s.description}` : ''} ({new Date(s.createdAt).toLocaleDateString()})</option>)}</optgroup>}
  </>

  return <div className="schema-studio" style={{ '--schema-grid-h': `${gridHeight}px`, '--schema-dock-h': `${dockHeight}px` } as CSSProperties}>
    <h2 className="schema-sr-only">Schema Compare</h2>
    <div className="schema-toolbar-wrap">
      <div className="schema-toolbar" role="toolbar" aria-label="Schema compare commands">
        <button type="button" className="schema-tool primary" aria-label="Compare schemas" onClick={() => compare()} disabled={!canCompare} title="Read both sides and list every difference">
          <Icon name="play" />{loading ? 'Comparing…' : 'Compare'}
        </button>
        <button type="button" className={`schema-tool ${optionsOpen ? 'pressed' : ''}`} aria-expanded={optionsOpen} aria-haspopup="dialog" aria-controls="schema-compare-options" onClick={() => setOptionsOpen(open => !open)} title="Comparison rules, object types and ignored names">
          <Icon name="sliders" />Options
        </button>
        <span className="schema-toolbar-divider" aria-hidden="true" />
        <button type="button" className="schema-tool primary-outline" onClick={buildScript} disabled={isWorking || !comparisonIsCurrent || !scriptSelection} title="Builds the update script for the ticked objects. Nothing is executed.">
          <Icon name="script" />{building ? 'Building…' : `Build update script (${scriptSelection})`}
        </button>
        <button type="button" className="schema-tool" onClick={buildDraft} disabled={isWorking || !comparisonIsCurrent || !scriptSelection} title="Drafts a migration file with an Up and a Down block from the selected changes">
          <Icon name="migration" />{draftBusy ? 'Drafting…' : `Save as migration… (${scriptSelection})`}
        </button>
        <button type="button" className="schema-tool" onClick={() => void exportComparison()} disabled={isWorking || !result || !comparisonIsCurrent}
          title="Saves a JSON file with both schemas, the comparison, the update script and the dependency problems found in it, to understand or reproduce a problem elsewhere. It holds object definitions but no connection strings and no table data.">
          <Icon name="download" />{exporting ? 'Exporting…' : 'Export'}
        </button>
        <label className={`schema-toolbar-toggle ${includeDrops ? 'danger' : ''}`} title="Script removal of selected destination-only objects and columns in selected table updates">
          <input type="checkbox" checked={includeDrops} onChange={event => { setIncludeDrops(event.target.checked); if (!event.target.checked) setSelectedKeys(current => current.filter(key => allObjects.find(item => item.key === key)?.status !== 'DestinationOnly')) }} /> Include destructive drops
        </label>
      </div>
      {optionsOpen && <OptionsPanel key={engine} engine={engine} isActive={isActive} types={types} setIncludedObjectTypes={setIncludedObjectTypes} options={options} setOptions={setOptions} nameOverrides={nameOverrides} busy={isWorking}
        onRemoveOverride={id => void removeNameOverride(id)} onClose={() => setOptionsOpen(false)} />}
    </div>

    <div className="schema-endpoints">
      <label>Source <select className="select" aria-label="Source" value={sourceValue} disabled={isWorking} onChange={event => setSourceValue(event.target.value)}>{endpointOptions}</select></label>
      <button type="button" className="schema-icon-button schema-swap" onClick={swapEndpoints} disabled={isWorking || (!sourceValue && !destinationValue)} aria-label="Swap source and destination" title="Swap source and destination"><Icon name="swap" size={18} /></button>
      <label>Destination <select className="select" aria-label="Destination" value={destinationValue} disabled={isWorking} onChange={event => setDestinationValue(event.target.value)}>{endpointOptions}</select></label>
    </div>

    <div className="schema-messages">
      {operationMessage && <OperationLoader message={operationMessage} compact />}
      {mismatch && <p className="error-message">Choose connections or snapshots from the same database engine.</p>}
      {!mismatch && engine !== 'sqlserver' && <p className="hint">{engineNames[engine]} compares exact definitions. Review dependencies before applying scripts. Complex changes need a manual migration.</p>}
      {!types.length && <p className="error-message">Include at least one object type to compare.</p>}
      {sourceValue === destinationValue && sourceValue && <p className="error-message">Source and destination must be different connections or snapshots.</p>}
      {error && <p className="error-message">{error}</p>}
      {result && !comparisonIsCurrent && <p className="schema-banner info" role="status"><Icon name="info" />{endpointsAreCurrent ? 'Comparison rules or object scope changed. Compare again to refresh results.' : 'Connections changed. Compare again to refresh results.'}</p>}
    </div>

    <div className="schema-main">
      <section className="schema-results" aria-label="Comparison results">
        {result && <div className="schema-grid-toolbar">
          <div className="schema-filter-chips" role="group" aria-label="Show">
            {statusCounts.map(([status, count]) => <label key={status} className={`schema-filter-chip status-${status} ${shown[status] ? 'on' : ''}`}>
              <input type="checkbox" checked={shown[status]} aria-label={`Show ${statusLabel[status].toLowerCase()} objects`} onChange={event => setShown(current => ({ ...current, [status]: event.target.checked }))} />
              <i aria-hidden="true" />{statusLabel[status]} <b>{count}</b>
            </label>)}
          </div>
          <span className="schema-diff-spacer" />
          <input className="input schema-search" type="search" aria-label="Filter objects" placeholder="Filter objects…" value={search} onChange={event => setSearch(event.target.value)} />
          <label className="schema-group-by">Group by <select className="select" aria-label="Group by" value={groupBy} onChange={event => setGroupBy(event.target.value as GroupBy)}>
            <option value="type">Type</option><option value="action">Action</option><option value="schema">Schema</option><option value="none">None</option>
          </select></label>
          {groupBy !== 'none' && <>
            <button type="button" className="schema-icon-button" onClick={() => setCollapsed(new Set())} aria-label="Expand all groups" title="Expand all groups"><Icon name="expand" /></button>
            <button type="button" className="schema-icon-button" onClick={() => setCollapsed(new Set(groups.map(group => group.id)))} aria-label="Collapse all groups" title="Collapse all groups"><Icon name="collapse" /></button>
          </>}
        </div>}
        <div className="schema-results-body">
          {!result
            ? <div className="schema-empty"><Icon name="database" size={34} /><strong>{loading ? 'Comparing…' : 'Compare two databases'}</strong>
              <span>Choose a source and a destination, then select <b>Compare</b>. Differences are listed here and each object opens as a side-by-side diff below. Nothing is changed on either database.</span></div>
            : !visibleObjects.length
              ? noDifferences ? <p className="success-message schema-results-note">No differences found in the supported schema objects.</p> : <p className="schema-results-note">No objects match the current filters.</p>
              : <ResultsGrid groups={groups} groupBy={groupBy} selectedKey={selectedKey} included={included} collapsed={collapsed} includeDrops={includeDrops} disabled={isWorking}
                onSelect={setSelectedKey} onInclude={toggle} onIncludeGroup={toggleGroup} onIncludeAll={toggleAll} onToggleCollapse={toggleCollapse} />}
        </div>
      </section>
      <Splitter value={gridHeight} onChange={setGridHeight} min={120} max={Math.max(240, Math.round(window.innerHeight * 0.65))} label="Resize results" />
      <div className="schema-diff-area">
        {result && selected
          ? <DiffPane object={selected} action={actionFor(selected, included.has(selected.key), includeDrops)} sourceLabel={sourceLabel} destinationLabel={destinationLabel} options={options} highlight={preferences.highlightEnabled} showColumnOrder={!!options.matchSourceColumnOrder}>
            {selected.columnOrderMismatch && <div className="schema-column-order" role="status">
              <strong>{selected.columnOrderMismatch.canReorder ? `Column order differs (${options.matchSourceColumnOrder ? 'counted as a difference' : 'ignored in comparison'})` : 'Column sets differ'}</strong>
              <p>Source: {selected.columnOrderMismatch.sourceColumns.join(' → ')}</p>
              <p>Destination: {selected.columnOrderMismatch.destinationColumns.join(' → ')}</p>
              {!selected.columnOrderMismatch.canReorder && <p className="hint">{selected.columnOrderMismatch.reason}</p>}
              {selected.columnOrderMismatch.canReorder && <button type="button" className="schema-tool" onClick={() => setDockTab('order')}>Script a reorder…</button>}
            </div>}
            {selected.nameMismatches && selected.nameMismatches.length > 0 && <div className="schema-name-mismatch" role="status">
              <div className="schema-name-mismatch-heading">
                <strong><Icon name="warning" />{selected.nameMismatches.length === 1 ? '1 constraint differs' : `${selected.nameMismatches.length} constraints differ`} only by an auto-generated name</strong>
                <span className="schema-panel-actions">
                  <button type="button" className="schema-tool" disabled={isWorking} onClick={() => setDockTab('names')}>Rename instead…</button>
                  {selected.nameMismatches.length > 1 && <button type="button" className="schema-tool" disabled={isWorking} onClick={() => ignoreNameMismatches(selected, selected.nameMismatches!)}>Ignore all</button>}
                </span>
              </div>
              <ul>{selected.nameMismatches.map(item => <li key={`${item.sourceName}|${item.destinationName}`}>
                <span className="kbd">{item.kind}</span>
                <code>{item.sourceName}</code><span aria-hidden="true">↔</span><code>{item.destinationName}</code>
                <button type="button" className="schema-tool" disabled={isWorking} onClick={() => ignoreNameMismatches(selected, [item])}>Ignore</button>
              </li>)}</ul>
            </div>}
          </DiffPane>
          : <div className="schema-empty compact"><Icon name="script" size={28} /><span>{result ? 'Select an object to compare its definitions side by side.' : 'The selected object’s definitions appear here, source on the left and destination on the right.'}</span></div>}
      </div>
    </div>

    <div className={`schema-dock ${activeTab ? 'open' : ''}`}>
      {activeTab && <Splitter value={dockHeight} onChange={setDockHeight} min={140} max={Math.max(260, Math.round(window.innerHeight * 0.7))} invert label="Resize panel" />}
      <div className="schema-dock-tabs" role="tablist" aria-label="Output panels" onKeyDown={moveDockTab}>
        {dockTabs.map(tab => <button key={tab.id} type="button" role="tab" id={`schema-dock-tab-${tab.id}`} aria-selected={activeTab === tab.id} aria-controls={activeTab === tab.id ? 'schema-dock-panel' : undefined}
          tabIndex={activeTab === tab.id || (!activeTab && tab.id === dockTabs[0].id) ? 0 : -1} onClick={() => setDockTab(activeTab === tab.id ? null : tab.id)}>
          <Icon name={tab.icon} />{tab.label}{tab.badge ? <span className="schema-tab-badge">{tab.badge}</span> : null}
        </button>)}
        <span className="schema-diff-spacer" />
        {activeTab && <button type="button" className="schema-icon-button" onClick={() => setDockTab(null)} aria-label="Collapse panel" title="Collapse panel"><Icon name="chevronDown" /></button>}
      </div>
      {activeTab && <div className="schema-dock-panel" id="schema-dock-panel" role="tabpanel" aria-labelledby={`schema-dock-tab-${activeTab}`}>
        {activeTab === 'script' && <UpdateScriptPanel script={script?.text ?? ''} current={comparisonIsCurrent} settingsCurrent={scriptSettingsAreCurrent} issues={script?.issues ?? []} building={building} summary={liveSummary} builtSummary={script?.summary ?? liveSummary}
          selectedCount={selectedKeys.length} includeDrops={includeDrops} droppableCount={droppableCount} sourceLabel={sourceLabel} destinationLabel={destinationLabel}
          onOpenQuery={onOpenQuery ? sql => onOpenQuery(sql, parseEndpoint(destinationValue).targetId) : undefined} />}
        {activeTab === 'migration' && draft && (comparisonIsCurrent
          ? <MigrationDraftEditor key={draft.content} draft={draft} onClose={() => { setDraft(undefined); setDockTab('script') }} onOpenDeploy={onOpenDeploy} />
          : <p className="schema-banner warn" role="status"><Icon name="warning" /> This draft was built from an earlier comparison. Compare again, then draft the migration again.</p>)}
        {activeTab === 'names' && <ConstraintNamesPanel tables={proposalTables} selected={selected} renameTables={renameTables} renameCount={renameCount} names={renameNames} onName={editName} onUseSuggestions={useSuggestedNames}
          side={adjustmentSide} onSide={side => { setAdjustmentSide(side); setAdjustmentOutput(undefined) }} sourceLabel={sourceLabel} destinationLabel={destinationLabel}
          busy={isWorking} current={comparisonIsCurrent} highlight={preferences.highlightEnabled} onGenerate={objects => void generateAdjustment('rename-keys', objects)} onGenerateBoth={object => void generateRenameScripts(object)}
          output={adjustmentOutput?.action === 'rename-keys' ? adjustmentOutput : undefined} onCloseOutput={() => setAdjustmentOutput(undefined)}
          bothScripts={renameScripts} onCloseBothScripts={() => setRenameScripts(undefined)} />}
        {activeTab === 'order' && <ColumnOrderPanel tables={orderTables} selected={selected} reorderTables={reorderTables} side={adjustmentSide} onSide={side => { setAdjustmentSide(side); setAdjustmentOutput(undefined) }}
          sourceLabel={sourceLabel} destinationLabel={destinationLabel} busy={isWorking} current={comparisonIsCurrent} highlight={preferences.highlightEnabled}
          onGenerate={objects => void generateAdjustment('reorder-columns', objects)} output={adjustmentOutput?.action === 'reorder-columns' ? adjustmentOutput : undefined} onCloseOutput={() => setAdjustmentOutput(undefined)} />}
      </div>}
    </div>

    <footer className="schema-statusbar" aria-label="Comparison status">
      {result
        ? <><span>{sourceLabel} → {destinationLabel}</span><span>{plural(changeCount, 'difference')} of {plural(allObjects.length, 'object')}</span>
          <span>{selectedKeys.length} selected for the script</span>
          <span className="schema-diff-spacer" />
          <span className={comparisonIsCurrent ? 'ok' : 'stale'}>{comparisonIsCurrent ? 'Up to date' : 'Out of date'}</span></>
        : <span>{loading ? 'Comparing…' : 'Ready'}</span>}
    </footer>
  </div>
}
