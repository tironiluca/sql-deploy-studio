import { useRef, useState, type CSSProperties, type KeyboardEvent, type ReactNode } from 'react'
import { engineNames } from '../connections'
import type { Target } from '../api'
import { groupConnections, GroupingToggle, serverAliases, serverAliasOf, useConnectionGrouping } from './ConnectionGroups'
import { useAccountPreference } from '../useAccountPreference'
import { headerStyle } from './ConnectionContext'
import ExplorerIcon from './ExplorerIcon'

export type ExplorerView = 'connections' | 'objects'

export function connectionDescription(target:Target) {
  return [target.name, target.engine && target.engine !== 'sqlserver' && engineNames[target.engine], target.connectionContext?.database, target.connectionContext?.server, target.connectionContext?.profileName].filter(Boolean).join(' · ')
}

interface Props {
  targets:Target[]
  selected:string[]
  onSelectionChange:(ids:string[]) => void
  loading:boolean
  onReload:() => void
  defaultId?:string
  preferenceError?:string
  onDefaultChange:(id?:string) => void
  suggestionTarget:string
  onBrowse:(id:string) => void
  onExplore:(id:string) => void
  databaseObjects:ReactNode
  metadataLoading:boolean
  metadataReady:boolean
  metadataError:boolean
  onRefreshMetadata:() => void
  view:ExplorerView
  onViewChange:(view:ExplorerView) => void
  onDone?:()=>void
  hidden:boolean
  children:ReactNode
}

function explorerGroups(targets:Target[], byServer:boolean) {
  if (byServer) return groupConnections(targets, true)
  const groups = new Map<string, Target[]>()
  for (const target of [...targets].sort((a,b) => a.name.localeCompare(b.name))) {
    const name = target.folder?.trim() || target.environment?.trim() || ''
    groups.set(name, [...(groups.get(name) ?? []), target])
  }
  return [...groups].sort(([a],[b]) => a.localeCompare(b))
}

function groupColor(name:string, targets:Target[]) {
  const saved = targets.find(target => headerStyle(target.connectionContext?.headerColor))?.connectionContext?.headerColor
  const colors = ['#b06791', '#b97e61', '#6975c5', '#5ba69e', '#b69a55']
  return saved || colors[Array.from(name).reduce((hash, char) => hash + char.charCodeAt(0), 0) % colors.length]
}

export default function QueryConnectionExplorer({ targets, selected, onSelectionChange, loading, onReload, defaultId, preferenceError, onDefaultChange, suggestionTarget, onBrowse, onExplore, databaseObjects, metadataLoading, metadataReady, metadataError, onRefreshMetadata, view, onViewChange, hidden, onDone, children }:Props) {
  const grouping = useConnectionGrouping()
  const favorites = useAccountPreference<string[]>('connection-favorites', [], value => Array.isArray(value) ? value : [])
  const [search, setSearch] = useState('')
  const [favoritesOnly, setFavoritesOnly] = useState(false)
  const [selectedOnly, setSelectedOnly] = useState(false)
  const [expandedConnections, setExpandedConnections] = useState<string[]>([])
  const [expandedDatabase, setExpandedDatabase] = useState('')
  const tabs = useRef<Array<HTMLButtonElement | null>>([])
  const terms = search.trim().toLocaleLowerCase().split(/\s+/).filter(Boolean)
  const aliases = serverAliases(targets)
  const filtered = targets.filter(target => {
    if ((favoritesOnly && !favorites.value.includes(target.id)) || (selectedOnly && !selected.includes(target.id))) return false
    const searchable = [target.name, engineNames[target.engine ?? 'sqlserver'], ...target.tags, target.folder, target.environment, target.description, target.connectionContext?.profileName, target.connectionContext?.server, serverAliasOf(target, aliases), target.connectionContext?.database].join(' ').toLocaleLowerCase()
    return terms.every(term => searchable.includes(term))
  })
  const allVisibleSelected = filtered.every(target => selected.includes(target.id))

  function toggleConnection(id:string) {
    setExpandedConnections(current => current.includes(id) ? current.filter(value => value !== id) : [...current, id])
  }

  function toggleDatabase(id:string) {
    if (expandedDatabase === id && suggestionTarget === id) setExpandedDatabase('')
    else { setExpandedDatabase(id); onExplore(id) }
  }

  function renderConnection(target:Target, nested:boolean) {
    const native = target.engine && target.engine !== 'sqlserver' ? engineNames[target.engine] : ''
    const context = target.connectionContext
    const favorite = favorites.value.includes(target.id)
    const open = expandedConnections.includes(target.id)
    const databaseOpen = expandedDatabase === target.id && suggestionTarget === target.id
    const details = [context?.server, context?.database, context?.profileName, ...target.tags, target.description].filter(Boolean).join(' · ')
    const status = suggestionTarget === target.id ? metadataLoading ? 'loading' : metadataError ? 'error' : metadataReady ? 'ready' : 'idle' : 'idle'
    const statusLabel = native ? 'Native SQL only' : { loading:'Loading database metadata', error:'Database metadata unavailable', ready:'Database metadata loaded', idle:'Expand the database to browse objects' }[status]
    return <div key={target.id} className={`query-connection-node${nested ? ' is-grouped' : ''}`}>
      <div className={`query-connection${selected.includes(target.id) ? ' checked' : ''}`}>
        <button type="button" className="query-connection-toggle" aria-label={`${open ? 'Collapse' : 'Expand'} ${target.name}`} aria-expanded={open} aria-controls={`connection-databases-${target.id}`} title={`${target.name}${details ? `\n${details}` : ''}`} onClick={() => toggleConnection(target.id)}>
          <ExplorerIcon name="chevron" expanded={open} />
          <span className="query-server-icon"><ExplorerIcon name="server" /><span className={`query-connection-status is-${status}`} title={statusLabel} /></span>
          <span className="query-tree-label">{target.name}{native && ' · '+native}</span>
          {target.id === defaultId && <span className="query-connection-default" title="New Query sessions start on this connection">default</span>}
        </button>
        <span id={`query-connection-details-${target.id}`} className="query-tree-description">{details}. {statusLabel}.</span>
        <div className="query-connection-row-actions">
          {!native && <button type="button" className="query-browse-objects" aria-label={`Browse objects for ${target.name}`} title="Open in Object explorer" onClick={() => onBrowse(target.id)}><ExplorerIcon name="objects" /></button>}
          <button type="button" className="query-connection-favorite" disabled={!favorites.ready || !!favorites.error} aria-pressed={favorite}
            aria-label={`${favorite ? 'Unfavorite' : 'Favorite'} ${target.name}`} title={favorite ? 'Remove from favorites' : 'Add to favorites'}
            onClick={() => favorites.setValue(favorite ? favorites.value.filter(id => id !== target.id) : [...favorites.value, target.id])}>{favorite ? '★' : '☆'}</button>
          <input type="checkbox" checked={selected.includes(target.id)} aria-label={[target.name, ...target.tags].join(' ')} aria-describedby={`query-connection-details-${target.id}`} title={`Run queries on ${target.name}`}
            onChange={e => onSelectionChange(e.target.checked ? [...selected, target.id] : selected.filter(id => id !== target.id))} />
        </div>
      </div>
      {open && <div id={`connection-databases-${target.id}`} className="query-connection-branch">
        {native ? <p className="query-sidebar-hint">{details} · Object explorer requires SQL Server.</p> : <details className="query-databases-folder" open>
          <summary className="query-tree-row"><ExplorerIcon name="chevron" /><ExplorerIcon name="folder" /><span>Databases</span></summary>
          <div className={`query-database-row${databaseOpen ? ' is-active' : ''}`}>
            <button type="button" className="query-tree-row" aria-label={`${databaseOpen ? 'Collapse' : 'Expand'} database ${context?.database || target.name} for ${target.name}`} aria-expanded={databaseOpen} aria-controls={`database-objects-${target.id}`} onClick={() => toggleDatabase(target.id)}>
              <ExplorerIcon name="chevron" expanded={databaseOpen} /><ExplorerIcon name="database" /><span className="query-tree-label">{context?.database || 'Current database'}</span>
            </button>
            {databaseOpen && <button type="button" className="query-tree-refresh" aria-label={`Refresh database objects for ${target.name}`} title="Refresh database objects" disabled={metadataLoading} onClick={onRefreshMetadata}><ExplorerIcon name="refresh" /></button>}
          </div>
          {databaseOpen && <div id={`database-objects-${target.id}`} className="query-database-objects">{databaseObjects}</div>}
        </details>}
      </div>}
    </div>
  }

  function switchTab(event:KeyboardEvent<HTMLButtonElement>, index:number) {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return
    event.preventDefault()
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? 1 : 1 - index
    onViewChange(next === 0 ? 'connections' : 'objects')
    tabs.current[next]?.focus()
  }

  return <aside id="query-explorer" className="query-sidebar" aria-label="Connections and objects" hidden={hidden}>
    <div className="query-sidebar-tabs" role="tablist" aria-label="Explorer views">
      {(['connections', 'objects'] as const).map((item, index) => <button key={item} ref={element => { tabs.current[index] = element }}
        id={`query-${item}-tab`} type="button" className="query-sidebar-tab" role="tab" aria-selected={view === item}
        aria-controls={`query-${item}-panel`} tabIndex={view === item ? 0 : -1} onClick={() => onViewChange(item)} onKeyDown={event => switchTab(event, index)}>
        {item === 'connections' ? <>Connections <span>{selected.length}</span></> : 'Objects'}
      </button>)}
    </div>
    <div id="query-connections-panel" className="query-sidebar-panel" role="tabpanel" aria-labelledby="query-connections-tab" hidden={view !== 'connections'}>
      <div className="query-connection-toolbar">
        <div className="query-sidebar-title"><span>Connections</span><div className="query-explorer-tools"><button type="button" className="query-tree-refresh" aria-label="Collapse all connections" title="Collapse all" onClick={() => { setExpandedConnections([]); setExpandedDatabase('') }}><ExplorerIcon name="collapse" /></button><button type="button" className="query-tree-refresh" aria-label="Reload connections" title="Reload connections" disabled={loading} onClick={onReload}><ExplorerIcon name="refresh" /></button></div></div>
        <input className="input" aria-label="Search query connections" type="search" value={search} onChange={e => setSearch(e.target.value)} placeholder="Search name, server, database, tag…" />
        <div className="query-connection-filters">
          <label><input type="checkbox" checked={favoritesOnly} disabled={!favorites.ready || !!favorites.error} onChange={e => setFavoritesOnly(e.target.checked)} />Favorites only</label>
          <label><input type="checkbox" checked={selectedOnly} onChange={e => setSelectedOnly(e.target.checked)} />Selected only</label>
          <GroupingToggle value={grouping.value} onChange={grouping.setValue} ready={grouping.ready} error={grouping.error} />
        </div>
        <div className="query-connection-actions">
          <span aria-live="polite">{filtered.length} of {targets.length} shown · {selected.length} selected</span>
          <button type="button" className="link-button" disabled={loading || !filtered.length || allVisibleSelected} onClick={() => onSelectionChange([...new Set([...selected, ...filtered.map(target => target.id)])])}>Select shown</button>
          <button type="button" className="link-button" disabled={!selected.length} onClick={() => onSelectionChange([])}>Clear</button>
          {selected.length === 1 && selected[0] === defaultId
            ? <button type="button" className="link-button" title="Start new Query sessions on the first connection again" onClick={() => onDefaultChange(undefined)}>Clear default</button>
            : <button type="button" className="link-button" disabled={selected.length !== 1} title={selected.length === 1 ? 'Start new Query sessions on the selected connection' : 'Select one connection to make it the default'} onClick={() => onDefaultChange(selected[0])}>Make default</button>}
        </div>
      </div>
      {favorites.error && <p className="query-catalog-error" role="alert">{favorites.error}</p>}
      {preferenceError && <p className="query-catalog-error" role="alert">{preferenceError}</p>}
      <div className="query-connections" aria-label="Available query connections" aria-busy={loading}>
        {loading ? <p className="query-sidebar-hint" role="status">Loading connections…</p> : !targets.length
          ? <p className="query-sidebar-hint">Add a connection in Available Connections to start querying.</p>
          : !filtered.length ? <div className="query-connection-empty"><p>No connections match your filters.</p><button className="link-button" type="button" onClick={() => { setSearch(''); setFavoritesOnly(false); setSelectedOnly(false) }}>Reset filters</button></div>
          : explorerGroups(filtered, grouping.value).map(([name, items]) => name
            ? <details className="connection-server-group query-tree-group" key={name} open style={{ '--group-color':groupColor(name, items) } as CSSProperties}>
              <summary><ExplorerIcon name="chevron" /><span className="query-group-marker" /><span className="query-tree-label">{name}</span><span className="query-tree-group-count"> ({items.length})</span></summary>
              {items.map(target => renderConnection(target, true))}
            </details>
            : <div key="ungrouped">{items.map(target => renderConnection(target, false))}</div>)}
      </div>
    </div>
    <div id="query-objects-panel" className="query-sidebar-panel" role="tabpanel" aria-labelledby="query-objects-tab" hidden={view !== 'objects'}>{children}</div>
    {onDone && <button type="button" className="query-tool" onClick={onDone}>Done</button>}
  </aside>
}
