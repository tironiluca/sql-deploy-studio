import { useEffect, useRef } from 'react'
import type { FormEvent, ReactNode } from 'react'
import { createPortal } from 'react-dom'
import SqlEditor from '../../components/SqlEditor'
import MigrationEngineCheck from '../../components/MigrationEngineCheck'
import MigrationAdaptationResult from '../../components/MigrationAdaptationResult'
import { SqlCode } from '../../sql/highlight'
import { hasValidName, isEditable } from '../../migrationEditor'
import type { MigrationEditorState } from '../../migrationEditor'

type Props = {
  editor: MigrationEditorState
  busy: boolean
  adapting: boolean
  error: string
  dirty: boolean
  canEdit: boolean
  isActive: boolean
  onChange: (editor: MigrationEditorState) => void
  onAdapt: () => void
  onSave: (event: FormEvent) => void
  onRemove: () => void
  onClose: () => void
  onImportFile: (file: File | undefined) => Promise<void>
  // Receives the button that was pressed, so focus can return to it when the editor closes.
  onEdit: (opener: HTMLElement) => void
  onOpenDeploy: (versions: string[]) => void
}

// The migration script panel. Creating and editing open it as a modal dialog; viewing and deleting show it inline.
export default function MigrationEditorDialog({ editor, busy, adapting, error, dirty, canEdit, isActive, onChange, onAdapt, onSave, onRemove, onClose, onImportFile, onEdit, onOpenDeploy }: Props) {
  const fileInput = useRef<HTMLInputElement>(null)
  const adaptationResult = useRef<HTMLDivElement>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  const dialog = useRef<HTMLDialogElement>(null)
  const editable = isEditable(editor)
  const validName = hasValidName(editor)

  useEffect(() => { heading.current?.focus() }, [editor.mode, editor.script?.file])

  useEffect(() => {
    if (isActive && editor.adaptation) adaptationResult.current?.scrollIntoView({block:'nearest'})
  }, [editor.adaptation, isActive])

  useEffect(() => {
    const element = dialog.current
    if (!editable || !isActive || !element) return
    element.showModal()
    heading.current?.focus()
    return () => element.close()
  }, [editable, isActive])

  function frame(content: ReactNode) {
    return editable ? createPortal(<dialog ref={dialog} className="migration-editor-dialog" aria-labelledby="migration-editor-title"
      onCancel={event => { event.preventDefault(); onClose() }}>{content}</dialog>, document.body) : content
  }

  return frame(<section className="migration-workspace" aria-label="Migration script">
    <div className="migration-heading">
      <h3 id="migration-editor-title" ref={heading} tabIndex={-1}>{editor.mode === 'new' ? 'New migration' : editor.mode === 'edit' ? 'Edit migration' : editor.mode === 'delete' ? 'Delete migration' : editor.file}</h3>
      <button className="btn nav-button" disabled={busy} onClick={onClose}>{editable ? 'Cancel edit' : 'Close script'}</button>
    </div>
    {editable ? <form className="migration-editor-form" onSubmit={onSave}>
      <div className="migration-editor-body"><fieldset className="migration-fields" disabled={busy}>
        <label>Migration file name<input className="input" required value={editor.file} readOnly={editor.mode !== 'new'} maxLength={150}
          onChange={event => onChange({ ...editor, file:event.target.value, adaptation:undefined })} aria-describedby="migration-file-hint" aria-invalid={!validName} /></label>
        <p id="migration-file-hint" className="hint">The text before the first underscore is the stable migration ID used in deployment history. Existing names and IDs stay fixed. Topic and version group are editable.</p>
        <div className="migration-metadata-fields">
          <label>Topic<input className="input" maxLength={100} value={editor.metadata.topic} onChange={e=>onChange({...editor,metadata:{...editor.metadata,topic:e.target.value}})}/></label>
          <label>Version group<input className="input" maxLength={100} value={editor.metadata.releaseVersion} onChange={e=>onChange({...editor,metadata:{...editor.metadata,releaseVersion:e.target.value}})}/></label>
          <label>Step<input className="input" type="number" min={0} max={2147483647} required value={editor.metadata.step} onChange={e=>onChange({...editor,metadata:{...editor.metadata,step:e.target.valueAsNumber}})}/></label>
        </div>
        {!validName && <p className="error-message">Use a .sql file name of up to 150 characters, without paths, special filename characters, or a leading dot.</p>}
        {editor.mode === 'new' && <label>Import SQL file<input ref={fileInput} className="file" type="file" accept=".sql" onChange={event => { void onImportFile(event.target.files?.[0]).finally(() => { if (fileInput.current) fileInput.current.value = '' }) }} /></label>}
        {editor.mode === 'edit' && <p className="migration-caution">Changing an Up script that was already applied causes drift. Prefer a new migration for changes to deployed databases. Review pending deployments before editing their scripts.</p>}
        <p className="hint">Use <code>-- +migrate Up</code> and <code>-- +migrate Down</code> for forward and rollback SQL. Plain SQL is one way.</p>
        <MigrationEngineCheck engine={editor.engine} disabled={busy} onChange={engine => onChange({...editor, engine, adaptation:undefined})} />
        <SqlEditor ariaLabel="Migration SQL" value={editor.content} onChange={content => onChange({ ...editor, content, adaptation:undefined })} rows={14} />
        {editor.adaptation && <div ref={adaptationResult}><MigrationAdaptationResult result={editor.adaptation} /></div>}
      </fieldset></div>
      <div className="migration-editor-footer">
        {error && <p className="error-message" role="alert">{error}</p>}
        <div className="migration-actions">
          <button className="btn nav-button" type="button" disabled={busy || !canEdit || !editor.content.trim()} onClick={onAdapt}>{editor.engine && editor.engine !== 'sqlserver' ? (adapting ? 'Checking…' : 'Check for deployment') : (adapting ? 'Adapting…' : 'Adapt for deployment')}</button>
          <button className="btn" type="submit" disabled={busy || !validName || !editor.content.trim() || (editor.mode === 'edit' && !dirty)}>{busy && !adapting ? 'Saving…' : editor.mode === 'new' ? 'Create migration' : 'Save changes'}</button>
        </div>
      </div>
    </form> : <>
      <p className="hint">Migration ID {editor.script?.version} · {editor.metadata.topic || 'Ungrouped'} / {editor.metadata.releaseVersion || 'No version group'} · Step {editor.metadata.step} · {editor.file}</p>
      {editor.mode === 'delete' && <div className="migration-caution">
        <p>Delete “{editor.file}”? This removes the saved file and its rollback script. It does not undo database changes. Applied databases will show this version as orphaned in Fleet. Saved deployment history is retained.</p>
        <p>Check pending and scheduled deployments before deleting a script they may need.</p>
        <div className="migration-actions"><button className="btn btn-danger" disabled={busy} onClick={onRemove}>Confirm delete</button><button className="btn nav-button" disabled={busy} onClick={onClose}>Cancel delete</button></div>
      </div>}
      <pre className="sql-code migration-preview" tabIndex={0} aria-label="Saved migration SQL"><SqlCode sql={editor.content} /></pre>
      {editor.mode === 'view' && <div className="migration-actions">
        <button className="btn nav-button" disabled={busy || !canEdit} onClick={event => onEdit(event.currentTarget)}>Edit script</button>
        <button className="btn" disabled={busy} onClick={() => onOpenDeploy([editor.script!.version])}>Open in Deploy</button>
      </div>}
    </>}
  </section>)
}
