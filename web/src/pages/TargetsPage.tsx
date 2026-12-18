import React, { useEffect, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { createTarget, deleteTarget, listTargets, Target, updateTarget, updateTargetHeaderColors } from '../api'
import '../styles/targets.css'
import { Fragment } from 'react'
import { groupConnections, GroupingToggle, serverAliases, serverAliasOf, useConnectionGrouping } from '../components/ConnectionGroups'
import { ConnectionLabel, HeaderColorPicker, headerStyle } from '../components/ConnectionContext'
import ConnectionProfiles from '../components/ConnectionProfiles'
import ConnectionStringEditor from '../components/ConnectionStringEditor'
import { hasWorkspacePermission, useWorkspace, useWorkspacePermission } from '../workspace'
import { apiFetch } from '../api'
import { useAccountPreference } from '../useAccountPreference'
import { errorMessage } from '../errors'
import { connectionPalette, engineNames, type DatabaseEngine } from '../connections'

export default function TargetsPage(){
  const {session}=useWorkspace()
  const grouping=useConnectionGrouping()
  const [collapsedServers,setCollapsedServers]=useState<string[]>([])
  const [headerColor,setHeaderColor]=useState('')
  const [serverAlias,setServerAlias]=useState('')
  const canManage=useWorkspacePermission('ManageConnections')
  const canQuery=useWorkspacePermission('Query')
  const {value:favorites,setValue:setFavorites,ready:favoritesReady,error:favoritesError}=useAccountPreference<string[]>('connection-favorites',[],value=>Array.isArray(value)?value.filter(v=>typeof v==='string'):[])
  const [favoritesOnly,setFavoritesOnly]=useState(false)
  const [folder,setFolder]=useState('')
  const [environment,setEnvironment]=useState('')
  const [description,setDescription]=useState('')
  const [background,setBackground]=useState(false)
  const [profileTarget,setProfileTarget]=useState<string>()
  const [items,setItems] = useState<Target[]>([])
  const [name,setName] = useState('')
  const [defaultName,setDefaultName] = useState('')
  const [engine,setEngine] = useState<DatabaseEngine>('sqlserver')
  const [conn,setConn] = useState('')
  const [tags,setTags] = useState('')
  const [filter,setFilter] = useState('')
  const [editingId,setEditingId] = useState<string>()
  const [deletingId,setDeletingId] = useState<string>()
  const [loading,setLoading] = useState(true)
  const [busy,setBusy] = useState(false)
  const [error,setError] = useState('')
  const [message,setMessage] = useState('')
  const [selectedIds,setSelectedIds] = useState<string[]>([])
  const [paletteOpen,setPaletteOpen] = useState(false)
  const [paletteFrom,setPaletteFrom] = useState('#ffff00')
  const [paletteTo,setPaletteTo] = useState('#ff0000')
  const [shareProject,setShareProject] = useState('')
  const [confirmShare,setConfirmShare] = useState(false)
  const [shareFailures,setShareFailures] = useState<{id:string, name:string, message:string}[]>([])
  const [duplicateFailures,setDuplicateFailures] = useState<string[]>([])
  const [editorOpen,setEditorOpen] = useState(false)
  const nameInput = useRef<HTMLInputElement>(null)
  const opener = useRef<HTMLElement | null>(null)
  useEffect(()=>{
    if(editorOpen){ nameInput.current?.focus(); return }
    // Return focus after the render, when the button that opened the dialog is enabled again.
    const target = opener.current
    opener.current = null
    if(target?.isConnected) target.focus()
  },[editorOpen])
  useEffect(()=>{
    if(!editorOpen || busy) return
    function onKey(event:KeyboardEvent){ if(event.key === 'Escape') resetForm() }
    document.addEventListener('keydown',onKey)
    return () => document.removeEventListener('keydown',onKey)
  },[editorOpen,busy])
  useEffect(()=>{
    let active = true
    listTargets().then(targets => { if(active) setItems(targets) })
      .catch(exception => { if(active) setError(errorMessage(exception, 'Could not load connections.')) })
      .finally(() => { if(active) setLoading(false) })
    return () => { active = false }
  },[])
  const visible = useMemo(()=> {
    const f = filter.trim().toLowerCase(), aliases = serverAliases(items)
    return items.filter(t => (!favoritesOnly || favorites.includes(t.id)) && ([t.name,engineNames[t.engine ?? 'sqlserver'],t.folder,t.environment,t.description,t.connectionContext?.server,serverAliasOf(t,aliases),t.connectionContext?.database].some(value=>value?.toLowerCase().includes(f)) || (t.tags||[]).some(tag => tag.toLowerCase().includes(f))))
      .sort((a,b) => a.name.localeCompare(b.name))
  }, [items, filter,favoritesOnly,favorites])
  // Only a private workspace can move connections into a project, and only into one where this person manages connections.
  const shareProjects = session.workspaces.filter(w => w.id.startsWith('project:') && hasWorkspacePermission(w.permissions,'ManageConnections'))
  const canShare = session.workspaceId.startsWith('user:') && shareProjects.length > 0
  const selectable = canManage || canShare
  const selected = items.filter(t => selectedIds.includes(t.id)).sort((a,b) => a.name.localeCompare(b.name) || a.id.localeCompare(b.id))
  const paletteColors = paletteOpen ? connectionPalette(paletteFrom, paletteTo, selected.length) : []
  const missingCredentials = paletteOpen ? selected.filter(target => !target.editableConnectionContext) : []
  const hiddenSelected = selected.filter(t => !visible.includes(t)).length
  const allVisibleSelected = visible.length > 0 && visible.every(t => selectedIds.includes(t.id))
  const shareDestination = shareProjects.find(w => w.id === shareProject)
  function toggleSelected(id:string){ setSelectedIds(current => current.includes(id) ? current.filter(v => v !== id) : [...current,id]); setConfirmShare(false) }
  function toggleAllVisible(){
    const shown = visible.map(t => t.id)
    setSelectedIds(current => allVisibleSelected ? current.filter(id => !shown.includes(id)) : [...new Set([...current,...shown])]); setConfirmShare(false)
  }
  function clearSelection() { setSelectedIds([]); setConfirmShare(false); setPaletteOpen(false) }
  async function applyPalette(event:React.FormEvent) {
    event.preventDefault()
    if (!canManage || busy || !selected.length || missingCredentials.length) return
    setBusy(true); setError(''); setMessage('')
    try {
      const updated = await updateTargetHeaderColors(selected.map((target, index) => ({
        targetId:target.id, revision:target.revision, entryId:target.editableConnectionContext!.entryId, headerColor:paletteColors[index],
      })))
      const byId = new Map(updated.map(target => [target.id, target]))
      setItems(current => current.map(target => byId.get(target.id) ?? target))
      setMessage(`Applied the header color palette to ${updated.length} ${updated.length === 1 ? 'connection' : 'connections'}.`)
    } catch(exception) {
      setError(errorMessage(exception, 'Could not apply the header color palette.'))
      try { setItems(await listTargets()) } catch { /* Keep the save error. */ }
    } finally { setBusy(false) }
  }
  async function shareSelected(){
    if(!shareDestination || !selected.length) return
    setBusy(true); setError(''); setMessage(''); setShareFailures([])
    try {
      const outcome = await apiFetch('/api/workspace/connections/share',{ method:'POST', headers:{'Content-Type':'application/json'},
        body:JSON.stringify({ projectId:shareDestination.id.slice(8), connections:selected.map(t => ({ targetId:t.id, revision:t.revision })) }) }) as { results:{ targetId:string, shared:boolean, message?:string|null }[] }
      const moved = new Set(outcome.results.filter(r => r.shared).map(r => r.targetId))
      setShareFailures(outcome.results.filter(r => !r.shared).map(r => ({ id:r.targetId, name:items.find(t => t.id === r.targetId)?.name ?? 'Unknown connection', message:r.message ?? 'It could not be shared.' })))
      setItems(current => current.filter(t => !moved.has(t.id)))
      setSelectedIds(current => current.filter(id => !moved.has(id)))
      if(profileTarget && moved.has(profileTarget)) setProfileTarget(undefined)
      setMessage(moved.size === outcome.results.length
        ? `Shared ${moved.size} ${moved.size === 1 ? 'connection' : 'connections'} with ${shareDestination.name}.`
        : `Shared ${moved.size} of ${outcome.results.length} connections with ${shareDestination.name}. The others stayed in your workspace.`)
    } catch(exception){
      setError(errorMessage(exception, 'Could not share the selected connections.'))
      // Some connections may have moved before the failure, so show what is really left.
      listTargets().then(setItems).catch(() => {})
    }
    finally { setBusy(false); setConfirmShare(false) }
  }
  async function duplicateSelected(){
    if(!shareDestination || !selected.length || selected.length>100 || busy) return
    setBusy(true);setError('');setMessage('');setDuplicateFailures([]);setShareFailures([])
    try {
      const outcome = await apiFetch('/api/workspace/connections/duplicate',{method:'POST',headers:{'Content-Type':'application/json'},
        body:JSON.stringify({projectId:shareDestination.id.slice(8),connections:selected.map(t=>({targetId:t.id,revision:t.revision}))})}) as {results:{targetId:string,copyId:string|null,message:string|null}[]}
      const copied = outcome.results.filter(r=>r.copyId)
      setSelectedIds(current=>current.filter(id=>!copied.some(r=>r.targetId===id)))
      setDuplicateFailures(outcome.results.filter(r=>!r.copyId).map(r=>`${items.find(t=>t.id===r.targetId)?.name ?? 'Connection'}: ${r.message ?? 'Could not duplicate.'}`))
      setMessage(`Duplicated ${copied.length} of ${outcome.results.length} connections to ${shareDestination.name}. Originals remain in My workspace. Copied credentials are personal; enable background use in the project when needed.`)
    } catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  // Closing the editor discards whatever was typed; a saved or cancelled form never lingers.
  function resetForm(){
    setEngine('sqlserver'); setEditorOpen(false); setHeaderColor(''); setServerAlias(''); setEditingId(undefined); setName(''); setDefaultName(''); setConn(''); setTags(''); setFolder(''); setEnvironment(''); setDescription(''); setBackground(false)
  }
  function openEditor(){ opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null; setError(''); setMessage(''); setEditorOpen(true) }
  function edit(target:Target){
    setEngine(target.engine ?? 'sqlserver')
    setFolder(target.folder ?? ''); setEnvironment(target.environment ?? ''); setDescription(target.description ?? '')
    setHeaderColor((target.editableConnectionContext ?? target.connectionContext)?.headerColor ?? '')
    setServerAlias((target.editableConnectionContext ?? target.connectionContext)?.serverAlias ?? '')
    setBackground(target.allowBackgroundUse ?? false)
    setEditingId(target.id); setName(target.name); setConn(''); setTags((target.tags||[]).join(', '))
    setDeletingId(undefined); openEditor()
  }
  async function save(event:React.FormEvent){
    event.preventDefault()
    const connectionName = name.trim() || defaultName
    if(busy || loading || !connectionName || (!editingId && !conn.trim())) return
    setBusy(true); setError(''); setMessage('')
    const values = { name:connectionName, tags:tags.split(',').map(s => s.trim()).filter(Boolean), folder, environment, description }
    try {
      const current = items.find(t=>t.id===editingId)
      // Only send the grant when it changed: saving it revises the credential, which sends reviewed requests back for review.
      const color = headerColor !== ((current?.editableConnectionContext ?? current?.connectionContext)?.headerColor ?? '') ? {headerColor}:{}
      const grant = background !== (current?.allowBackgroundUse ?? false) ? { allowBackgroundUse:background } : {}
      const alias = serverAlias.trim()
      const serverName = alias !== ((current?.editableConnectionContext ?? current?.connectionContext)?.serverAlias ?? '') ? { serverAlias:alias } : {}
      const target = editingId
        ? await updateTarget(editingId, { ...values, connectionString:conn.trim() ? conn : undefined, revision:current?.revision, ...grant, ...color, ...serverName })
        : await createTarget({ ...values, engine, connectionString:conn, allowBackgroundUse:background, ...(headerColor ? {headerColor}:{}), ...(alias ? { serverAlias:alias }:{}) })
      setItems(current => [...current.filter(t => t.id !== target.id), target])
      setMessage(editingId ? 'Connection updated.' : 'Connection added.')
      resetForm()
    } catch(exception){ setError(errorMessage(exception, 'Could not save connection.')) }
    finally { setBusy(false) }
  }
  async function remove(target:Target){
    setBusy(true); setError(''); setMessage('')
    try {
      await deleteTarget(target.id,target.revision)
      setItems(current => current.filter(t => t.id !== target.id))
      setDeletingId(undefined)
      if(editingId === target.id) resetForm()
      setMessage('Connection deleted.')
    } catch(exception){ setError(errorMessage(exception, 'Could not delete connection.')) }
    finally { setBusy(false) }
  }
  return (
    <div className="card connections-page">
      <header className="connections-heading">
        <div>
          <h2>Available Connections</h2>
          <p className="hint">{session.workspaceId.startsWith('user:') ? 'Your private connections. Duplicate or share selected connections with a project when needed.' : 'Shared connections in the selected workspace. Credential profiles control who can use them.'}</p>
        </div>
        {canManage && <button className="btn" type="button" disabled={busy} onClick={openEditor}>Add connection</button>}
      </header>
      {canManage && editorOpen && createPortal(<div className="connection-dialog-overlay"><form className="connection-editor connection-dialog" role="dialog" aria-modal="true" onSubmit={save} aria-labelledby="connection-editor-title">
        <div className="connection-editor-heading">
          <h3 id="connection-editor-title">{editingId ? 'Edit connection' : 'Add connection'}</h3>
          <p className="hint">{editingId ? 'Update the details below, then save your changes.' : engine === 'sqlserver' ? 'Enter a server and credentials. Leave Database blank to use the login default.' : 'Enter a TCP host and password credentials. You can discover databases before saving.'}</p>
        </div>
        <div className="connection-editor-grid">
          <section className="connection-editor-section" aria-labelledby="connection-details-title">
            <h4 id="connection-details-title">Connection details</h4>
            <label>Name
              <input ref={nameInput} className="input" required={!defaultName} value={name} onChange={e=>setName(e.target.value)} disabled={busy} placeholder={defaultName || 'e.g. Production reporting'} />
            </label>
            <label>Database engine<select className="select" disabled={busy || !!editingId} value={engine}
              onChange={event=>{setEngine(event.target.value as DatabaseEngine);setConn('');setDefaultName('');setBackground(false);setError('')}}>
              {Object.entries(engineNames).map(([id,label])=><option key={id} value={id}>{label}</option>)}
            </select></label>
            <ConnectionStringEditor engine={engine} key={editingId ?? engine} value={conn} onChange={(value,suggestedName)=>{setConn(value);setDefaultName(suggestedName ?? '')}} required={!editingId} disabled={busy}
              serverFirst={!editingId} canDiscover={canQuery}
              hint={editingId ? 'Leave blank to keep the saved connection string.' : undefined}
              placeholder={editingId ? 'Saved connection string is unchanged' : engine === 'postgresql' ? 'Host=…;Username=…;Password=…' : 'Server=…;Database=…;…'}/>
          </section>
          <section className="connection-editor-section" aria-labelledby="connection-organization-title">
            <h4 id="connection-organization-title">Organization <span className="connection-optional">Optional</span></h4>
            <div className="connection-metadata-grid">
              <label>Folder<input className="input" value={folder} onChange={e=>setFolder(e.target.value)} disabled={busy} placeholder="e.g. Finance"/></label>
              <label>Environment<input className="input" value={environment} onChange={e=>setEnvironment(e.target.value)} disabled={busy} placeholder="e.g. Production"/></label>
              <label>Tags (comma separated)
                <input className="input" value={tags} onChange={e=>setTags(e.target.value)} disabled={busy} placeholder="e.g. reporting, read-only" />
              </label>
              <label>Description<input className="input" value={description} onChange={e=>setDescription(e.target.value)} disabled={busy} placeholder="What is this connection used for?"/></label>
              <label>Server name<input className="input" value={serverAlias} onChange={e=>setServerAlias(e.target.value)} disabled={busy} maxLength={100} placeholder="e.g. Production SQL" aria-describedby="server-name-hint"/>
                <small id="server-name-hint" className="hint">Names this server when grouping by server. Connections on the same server share it.</small>
              </label>
            </div>
          </section>
          <section className="connection-editor-section connection-appearance" aria-labelledby="connection-appearance-title">
            <h4 id="connection-appearance-title">Appearance <span className="connection-optional">Optional</span></h4>
            <HeaderColorPicker value={headerColor} onChange={setHeaderColor} disabled={busy} previewName={name || defaultName || 'Connection name'}/>
          </section>
        </div>
        {error && <p className="error-message connection-editor-error" role="alert">{error}</p>}
        <div className="connection-editor-footer">
          {engine === 'sqlserver' ? <label className="schema-toggle connection-background"><input type="checkbox" checked={background} onChange={e=>setBackground(e.target.checked)} disabled={busy}/>Allow this credential for background deployments and schedules</label> : <p className="hint">Interactive SQL only. Queries require Deploy permission and a ReadWrite profile.</p>}
          <div className="connection-actions">
            <button className="btn nav-button" type="button" disabled={busy} onClick={resetForm}>{editingId ? 'Cancel edit' : 'Cancel'}</button>
            <button className="btn" type="submit" disabled={busy || loading || !(name.trim() || defaultName) || (!editingId && !conn.trim())}>{busy ? 'Please wait…' : editingId ? 'Save changes' : 'Add'}</button>
          </div>
        </div>
      </form></div>,document.body)}
      {error && !editorOpen && <p className="error-message" role="alert">{error}</p>}
      {favoritesError && <p role="alert">{favoritesError}</p>}
      {message && <p role="status">{message}</p>}
      {duplicateFailures.length>0 && <div role="alert" className="error-message"><p>These connections could not be duplicated:</p><ul>{duplicateFailures.map((failure,i)=><li key={i}>{failure}</li>)}</ul></div>}
      <div className="connection-toolbar">
        <div className="connection-library-heading">
          <h3>Saved connections</h3>
          <span className="hint">{visible.length === items.length ? items.length : `${visible.length} of ${items.length}`} {items.length === 1 ? 'connection' : 'connections'}</span>
        </div>
        <label className="connection-filter">Filter by name or tag
          <input className="input" value={filter} onChange={e=>setFilter(e.target.value)} placeholder="Search connections…" />
        </label>
        <div className="connection-view-options">
          <label className="schema-toggle"><input type="checkbox" checked={favoritesOnly} onChange={e=>setFavoritesOnly(e.target.checked)}/>Show my favorites only</label>
          <GroupingToggle value={grouping.value} onChange={grouping.setValue} ready={grouping.ready} error={grouping.error}/>
        </div>
      </div>
      {shareFailures.length > 0 && <div role="alert" className="error-message share-failures">
        <p>{shareFailures.length === 1 ? 'This connection was not shared:' : `These ${shareFailures.length} connections were not shared:`}</p>
        <ul>{shareFailures.map(f => <li key={f.id}><strong>{f.name}</strong>: {f.message}</li>)}</ul>
      </div>}
      {selectable && selected.length > 0 && <div className="bulk-share" role="group" aria-label={canShare ? 'Share selected connections' : 'Selected connections'}>
        <strong>{selected.length} selected{hiddenSelected > 0 && <small> ({hiddenSelected} hidden by the filter)</small>}</strong>
        {canManage && <button type="button" className="btn nav-button" aria-expanded={paletteOpen} aria-controls={paletteOpen ? 'connection-palette' : undefined} disabled={busy} onClick={()=>setPaletteOpen(open => !open)}>Header color palette</button>}
        {canShare && <>
        <label>Share with project
          <select className="select" value={shareProject} disabled={busy} onChange={e=>{setShareProject(e.target.value);setConfirmShare(false)}}>
            <option value="">Choose a project</option>{shareProjects.map(w => <option key={w.id} value={w.id}>{w.name}</option>)}
          </select>
        </label>
        <p className="hint">Duplicate creates independent project connections and keeps your originals. Copied credentials stay personal and start with background use off. Maximum 100 per request.</p>
        <button className="btn" disabled={busy || !shareDestination || selected.length>100} onClick={()=>void duplicateSelected()}>Duplicate selected to project</button>
        {confirmShare && shareDestination
          ? <>
            <p className="bulk-share-confirm">Move {selected.length === 1 ? '1 connection' : `${selected.length} connections`} into “{shareDestination.name}”? Your credentials stay personal, and earlier private history stays private.</p>
            <button className="btn" disabled={busy} onClick={shareSelected}>{busy ? 'Sharing…' : 'Confirm share'}</button>
            <button className="btn nav-button" disabled={busy} onClick={()=>setConfirmShare(false)}>Cancel share</button>
          </>
          : <button className="btn" disabled={busy || !shareDestination || selected.length>100} onClick={()=>{setShareFailures([]);setConfirmShare(true)}}>Share selected</button>}
        </>}
        <button className="btn nav-button" disabled={busy} onClick={clearSelection}>Clear selection</button>
        {canManage && paletteOpen && <form id="connection-palette" className="connection-palette" aria-label="Header color palette" onSubmit={applyPalette}>
          <div className="header-color-controls">
            <label>From color<input type="color" value={paletteFrom} onChange={e => setPaletteFrom(e.target.value)} disabled={busy}/></label>
            <label>To color<input type="color" value={paletteTo} onChange={e => setPaletteTo(e.target.value)} disabled={busy || selected.length === 1}/></label>
            <button className="btn" type="submit" disabled={busy || missingCredentials.length > 0}>Apply palette</button>
          </div>
          {missingCredentials.length > 0 && <p className="hint">A personal credential is required for {missingCredentials.map(target => target.name).join(', ')}.</p>}
          <ul className="connection-palette-preview" aria-label="Palette preview">{selected.map((target, index) => <li key={target.id} style={headerStyle(paletteColors[index])}>{target.name}</li>)}</ul>
        </form>}
      </div>}
      <div className="connection-table-wrapper" role="region" aria-label="Saved connections" tabIndex={0}>
      <table className="table">
        <thead><tr>{selectable && <th scope="col" className="connection-select"><input type="checkbox" aria-label="Select all shown connections" checked={allVisibleSelected} disabled={busy || !visible.length} ref={el=>{if(el)el.indeterminate=!allVisibleSelected && visible.some(t=>selectedIds.includes(t.id))}} onChange={toggleAllVisible}/></th>}<th scope="col">Name</th><th scope="col">Tags</th><th scope="col">Masked Connection</th><th scope="col">Actions</th></tr></thead>
        <tbody>
          {groupConnections(visible,grouping.value).map(([server,group])=><Fragment key={server || 'flat'}>{server && <tr><th colSpan={selectable ? 5 : 4}><button className="link-button" aria-expanded={!collapsedServers.includes(server)} onClick={()=>setCollapsedServers(current=>current.includes(server)?current.filter(value=>value!==server):[...current,server])}>{collapsedServers.includes(server)?'▸':'▾'} {server} ({group.length})</button></th></tr>}{(!server || !collapsedServers.includes(server)) && group.map(t => <tr key={t.id}>
            {selectable && <td className="connection-select"><input type="checkbox" aria-label={`Select ${t.name}`} checked={selectedIds.includes(t.id)} disabled={busy} onChange={()=>toggleSelected(t.id)}/></td>}
            <td><button className="link-button" disabled={!favoritesReady} aria-label={`Favorite ${t.name}`} aria-pressed={favorites.includes(t.id)} onClick={()=>setFavorites(current=>current.includes(t.id)?current.filter(id=>id!==t.id):[...current,t.id])}>{favorites.includes(t.id)?'★':'☆'}</button> <ConnectionLabel name={t.name} context={t.connectionContext}/><small> · {engineNames[t.engine ?? 'sqlserver']}</small>{t.environment && <small> · {t.environment}</small>}{t.folder && <small> / {t.folder}</small>}</td><td>{(t.tags||[]).join(', ')}</td><td className="connection-string">{t.connectionStringMasked}</td>
            <td>{deletingId === t.id ? <div>
              <p>Delete “{t.name}”? This removes the saved connection. History and snapshots are retained.</p>
              <div className="connection-actions">
                <button className="btn btn-danger" disabled={busy} onClick={()=>remove(t)}>Confirm delete</button>
                <button className="btn nav-button" disabled={busy} onClick={()=>setDeletingId(undefined)}>Cancel delete</button>
              </div>
            </div> : <div className="connection-actions">
              <button className="btn nav-button" disabled={busy || !canManage} onClick={()=>edit(t)}>Edit</button>
              {canShare && <button className="btn nav-button" disabled={busy} onClick={()=>{setSelectedIds([t.id]);setConfirmShare(false)}}>Duplicate to project</button>}
              <button className="btn nav-button" disabled={busy || !canQuery} onClick={()=>setProfileTarget(profileTarget===t.id ? undefined:t.id)}>Credentials and sharing</button>
              <button className="btn nav-button" disabled={busy || !canQuery} onClick={async()=>{setBusy(true);setError('');setMessage('');try{const result=await apiFetch(`/api/targets/${t.id}/test`,{method:'POST'});setMessage(`Connected to ${result.server} / ${result.database}.`)}catch(e){setError((e as Error).message)}finally{setBusy(false)}}}>Test connection</button>
              <button className="btn btn-danger" disabled={busy || !canManage} onClick={()=>{ setDeletingId(t.id); setError(''); setMessage('') }}>Delete</button>
            </div>}</td>
          </tr>)}</Fragment>)}
          {!visible.length && <tr><td colSpan={selectable ? 5 : 4} className="hint">{loading ? 'Loading connections…' : items.length ? 'No connections match your search.' : 'No connections registered yet.'}</td></tr>}
        </tbody>
      </table>
      </div>
      {profileTarget && items.some(t=>t.id===profileTarget) && <ConnectionProfiles key={profileTarget} target={items.find(t=>t.id===profileTarget)!} onShared={()=>{setItems(current=>current.filter(t=>t.id!==profileTarget));setProfileTarget(undefined);setMessage('Connection moved to its destination workspace.')}}/>}
    </div>
  )
}
