import { useEffect, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import * as api from '../api'
import { useWorkspacePermission } from '../workspace'
import PersonalMigrationImport from '../components/PersonalMigrationImport'
import GitReleaseDelivery from '../components/GitReleaseDelivery'
import MigrationTemplates from '../components/MigrationTemplates'
import MigrationEditorDialog from './migrations/MigrationEditorDialog'
import MigrationBulkMetadata from './migrations/MigrationBulkMetadata'
import MigrationListToolbar from './migrations/MigrationListToolbar'
import MigrationTable from './migrations/MigrationTable'
import { hasValidName, isEditable, isEditorDirty, migrationTemplate, newMigrationFileName, sameMetadata, savedMetadata } from '../migrationEditor'
import type { MigrationEditorState, MigrationMetadataUpdate } from '../migrationEditor'
import { useUnsavedChangesGuard } from '../useUnsavedChangesGuard'
import { errorMessage } from '../errors'
import '../styles/migrations.css'

const messageOf = (error:unknown) => errorMessage(error, 'The migration request failed. Please try again.')

export default function MigrationsPage({ isActive = true, onOpenDeploy }: { isActive?:boolean, onOpenDeploy:(versions:string[]) => void }) {
  const canEdit = useWorkspacePermission('Deploy')
  const [items,setItems] = useState<api.MigrationFile[]>([])
  const [filter,setFilter] = useState('')
  const [loading,setLoading] = useState(true)
  const [reload,setReload] = useState(0)
  const [listError,setListError] = useState('')
  const [error,setError] = useState('')
  const [message,setMessage] = useState('')
  const [busy,setBusy] = useState(false)
  const [adapting,setAdapting] = useState(false)
  const [editor,setEditor] = useState<MigrationEditorState>()
  const [selected,setSelected] = useState<string[]>([])
  const newButton = useRef<HTMLButtonElement>(null)
  const opener = useRef<HTMLElement | null>(null)
  const editable = isEditable(editor)
  // Keep a new draft's generated name stable when deciding whether it was edited.
  const initialName = useRef('')
  const dirty = isEditorDirty(editor, initialName.current)
  const canLeave = useUnsavedChangesGuard(dirty, 'Discard your unsaved migration changes?')

  useEffect(() => {
    if (!isActive) return
    let active = true
    setLoading(true); setListError('')
    api.listMigrations().then(list => { if (active) {setItems(list);setSelected(current=>current.filter(f=>list.some(m=>m.file===f)))} })
      .catch(error => { if (active) setListError(messageOf(error)) })
      .finally(() => { if (active) setLoading(false) })
    return () => { active = false }
  }, [reload, isActive])

  useEffect(() => {
    if (editable || busy || !isActive || !opener.current) return
    const target = opener.current
    opener.current = null
    if (target.isConnected) target.focus()
    else newButton.current?.focus()
  }, [editable, busy, isActive])

  function create() {
    if (busy || !canLeave()) return
    opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null
    initialName.current = newMigrationFileName()
    setEditor({ mode:'new', file:initialName.current, content:migrationTemplate, metadata:api.migrationMetadata({}) }); setError(''); setMessage('')
  }
  async function open(file:string, mode:'view'|'edit'|'delete') {
    if (busy || !canLeave()) return
    if (mode === 'edit') opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null
    setBusy(true); setError(''); setMessage('')
    try {
      const script = await api.getMigration(file)
      setEditor({ mode, script, file:script.file, content:script.content, metadata:api.migrationMetadata(script) })
    } catch (error) { setError(messageOf(error)) }
    finally { setBusy(false) }
  }
  function edit(button:HTMLElement) {
    if (!editor) return
    opener.current = button
    setEditor({ ...editor, mode:'edit' })
  }
  function close() {
    if (busy || !canLeave()) return
    setEditor(undefined); setError('')
  }
  async function importFile(file:File | undefined) {
    if (!file || !editor || busy) return
    if (!/\.sql$/i.test(file.name)) { setError('Choose a .sql file.'); return }
    if (file.size > 10 * 1024 * 1024) { setError('The migration is larger than 10 MB.'); return }
    setBusy(true); setError('')
    try { setEditor({ ...editor, file:file.name, content:await file.text(), adaptation:undefined }) }
    catch { setError('Could not read the selected SQL file.') }
    finally { setBusy(false) }
  }
  async function adapt() {
    if (!editor || !editable || !canEdit || busy || !editor.content.trim()) return
    setBusy(true); setAdapting(true); setError('')
    setEditor({ ...editor, adaptation:undefined })
    try {
      const result = await api.adaptMigration(editor.content, editor.file.trim(), editor.engine)
      setEditor({ ...editor, content:result.sql, adaptation:result })
    } catch (error) { setError(messageOf(error)) }
    finally { setBusy(false); setAdapting(false) }
  }
  async function save(event:FormEvent) {
    event.preventDefault()
    if (!editor || busy || !hasValidName(editor) || !editor.content.trim()) return
    setBusy(true); setError(''); setMessage('')
    try {
      const metadata = sameMetadata(editor.metadata, savedMetadata(editor)) ? undefined : editor.metadata
      if (editor.mode === 'new') await api.saveMigration(editor.file.trim(), editor.content, false, metadata)
      else if (editor.mode === 'edit' && editor.script) await api.updateMigration(editor.script.file, editor.content, editor.script.revision, metadata)
      else return
      setMessage(editor.mode === 'new' ? 'Migration created.' : 'Migration updated.')
      setEditor(undefined); setReload(n => n + 1)
    } catch (error) { setError(messageOf(error)) }
    finally { setBusy(false) }
  }
  async function saveBulk(scripts:MigrationMetadataUpdate[]) {
    if (busy || loading || listError || !scripts.length || !canLeave()) return false
    setBusy(true);setError('');setMessage('')
    try {
      setItems(await api.updateMigrationMetadata(scripts));setEditor(undefined)
      setMessage(`Updated metadata for ${scripts.length} ${scripts.length===1?'migration':'migrations'}.`)
      return true
    } catch(error){setError(messageOf(error)); return false}finally{setBusy(false)}
  }
  function openSelectedInDeploy() {
    if (canLeave()) onOpenDeploy(items.filter(m=>selected.includes(m.file)).map(m=>m.version))
  }
  async function remove() {
    if (!editor?.script || busy) return
    setBusy(true); setError(''); setMessage('')
    try {
      await api.deleteMigration(editor.script.file, editor.script.revision)
      setMessage('Migration deleted.'); setEditor(undefined); setReload(n => n + 1)
    } catch (error) { setError(messageOf(error)) }
    finally { setBusy(false) }
  }

  const needle = filter.trim().toLowerCase()
  const visible = items.filter(item => `${item.file} ${item.version} ${item.topic ?? ''} ${item.releaseVersion ?? ''}`.toLowerCase().includes(needle))
  const hiddenSelected = selected.length - visible.filter(m=>selected.includes(m.file)).length

  return <div className="card migrations-page">
    <div className="migration-heading">
      <div><h2>Migration Scripts</h2><p className="hint">Organize scripts by topic, version group and step. Select scripts to edit their metadata or open them in Deploy.</p></div>
      <div className="migration-actions">
        <button ref={newButton} className="btn" disabled={busy || !canEdit} onClick={create}>New migration</button>
        <button className="btn nav-button" disabled={busy || loading} onClick={() => setReload(n => n + 1)}>Refresh migrations</button>
      </div>
    </div>
    {message && <p className="success-message" role="status">{message}</p>}
    {error && !editable && <p className="error-message" role="alert">{error}</p>}
    <div className="migration-tools">
      <PersonalMigrationImport onImported={()=>setReload(n=>n+1)}/>
      {canEdit && <GitReleaseDelivery/>}
      {canEdit && <MigrationTemplates onOpenDeploy={onOpenDeploy}/>}
    </div>
    {editor && <MigrationEditorDialog editor={editor} busy={busy} adapting={adapting} error={error} dirty={dirty} canEdit={canEdit} isActive={isActive}
      onChange={setEditor} onAdapt={() => void adapt()} onSave={save} onRemove={() => void remove()} onClose={close} onImportFile={importFile} onEdit={edit} onOpenDeploy={onOpenDeploy} />}
    <MigrationListToolbar filter={filter} onFilterChange={setFilter} visibleCount={visible.length} totalCount={items.length} loading={loading} listError={listError} />
    {canEdit && <MigrationBulkMetadata items={items} selected={selected} hiddenCount={hiddenSelected} busy={busy} unavailable={loading || !!listError}
      onSave={saveBulk} onClear={() => setSelected([])} onOpenSelected={openSelectedInDeploy} />}
    {listError && <div><p className="error-message" role="alert">{listError}</p><button className="btn nav-button" disabled={loading} onClick={() => setReload(n => n + 1)}>Retry migrations</button></div>}
    <MigrationTable visible={visible} totalCount={items.length} canEdit={canEdit} busy={busy} loading={loading} listError={listError}
      selected={selected} setSelected={setSelected} onOpen={(file, mode) => void open(file, mode)} />
  </div>
}
