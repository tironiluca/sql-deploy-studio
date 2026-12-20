import { useState } from 'react'
import * as api from '../api'
import { errorMessage } from '../errors'
import type { DatabaseEngine } from '../connections'
import { referenceQueryScript } from '../sql/referenceData'

type Props = {
  engine?: DatabaseEngine
  draft: api.SchemaMigrationDraft
  onClose: () => void
  // Opens the Deploy page with the saved migration ticked.
  onOpenDeploy?: (versions: string[]) => void
  onSaved?: (saved:{file:string,version:string}) => void
  onOpenQuery?: (sql:string) => void
}

// A Schema Compare result as migration-file text, for a person to read, edit and save.
// Nothing is run: saving only writes the file to the migrations folder.
export default function MigrationDraftEditor({ engine, draft, onClose, onOpenDeploy, onSaved, onOpenQuery }: Props) {
  const [fileName, setFileName] = useState(draft.fileName)
  const [content, setContent] = useState(draft.content)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const [saved, setSaved] = useState<{ file: string, version: string }>()

  async function save() {
    setSaving(true); setError('')
    try { const result=await api.saveMigration(fileName.trim(), content);setSaved(result);onSaved?.(result) }
    catch (e) { setError(errorMessage(e, 'Could not save the migration.')) }
    finally { setSaving(false) }
  }

  return <section className="migration-draft" aria-label="Migration draft">
    <div className="button-row"><h3>Migration draft</h3><button className="btn nav-button" onClick={onClose}>Close draft</button></div>
    <p className="hint">{draft.objectCount} object{draft.objectCount === 1 ? '' : 's'} in a migration draft. Review its forward SQL, rollback availability and warnings before saving. Saving does not run it. Atomic migrations can be tested in a transaction; External migrations commit their own work and require a disposable sandbox.</p>
    {draft.warnings.length > 0 && <ul className="migration-draft-warnings" aria-label="Draft warnings">{draft.warnings.map(warning => <li key={warning}>{warning}</li>)}</ul>}
    <div className="migration-draft-fields">
      <label>File name <input className="input" value={fileName} disabled={!!saved || saving} onChange={event => setFileName(event.target.value)} aria-describedby="migration-draft-name-hint" /></label>
      <p id="migration-draft-name-hint" className="hint">The text before the first underscore is the version. Versions are applied in alphabetical order, so keep them the same width.</p>
    </div>
    <textarea className="textarea" aria-label="Migration SQL" spellCheck={false} value={content} disabled={!!saved || saving} onChange={event => setContent(event.target.value)} />
    {error && <p className="error-message" role="alert">{error}</p>}
    {onOpenQuery && <button className="btn" disabled={saving || !content.trim()} onClick={()=>{try{onOpenQuery(referenceQueryScript(content, engine))}catch(e){setError(errorMessage(e,'Could not open the forward script.'))}}}>Open update script in Query</button>}
    {saved
      ? <div className="button-row"><p className="success-message" role="status">Saved {saved.file} (version {saved.version}).</p>
        {onOpenDeploy && <button className="btn" onClick={() => onOpenDeploy([saved.version])}>Open in Deploy</button>}</div>
      : <div className="button-row"><button className="btn" onClick={() => void save()} disabled={saving || !fileName.trim() || !content.trim()}>{saving ? 'Saving…' : 'Save as migration'}</button></div>}
  </section>
}
