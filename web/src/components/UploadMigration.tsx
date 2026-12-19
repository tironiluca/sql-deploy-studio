import { adaptMigration, workspaceFetch, type MigrationAdaptation } from '../api'
import { useId, useRef, useState } from 'react'
import { SqlCode } from '../sql/highlight'
import OperationLoader from './OperationLoader'
import { isValidMigrationFileName, newMigrationFileName } from '../migrationEditor'
import MigrationEngineCheck from './MigrationEngineCheck'
import type { DatabaseEngine } from '../connections'
import MigrationAdaptationResult from './MigrationAdaptationResult'

const migrationTemplate = `-- +migrate Up
-- Describe and implement the forward change below.


-- +migrate Down
-- Describe and implement the rollback below.
`

const newFileName = () => newMigrationFileName('pasted_migration')

type Props = {
  // Called after a successful upload with the new script's file name and version.
  onUploaded?: (uploaded: { file:string, version:string }) => void
}

export default function UploadMigration({ onUploaded }: Props){
  const id = useId()
  const editor = useRef<HTMLTextAreaElement>(null)
  const [source,setSource] = useState<'file'|'paste'>('file')
  const [file,setFile] = useState<File|null>(null)
  const [fileName,setFileName] = useState(newFileName)
  const [sql,setSql] = useState('')
  const [msg,setMsg] = useState('')
  const [preview,setPreview] = useState('')
  const [uploading,setUploading] = useState(false)
  const [pasting,setPasting] = useState(false)
  const [engine,setEngine] = useState<DatabaseEngine>('sqlserver')
  const [adapting,setAdapting] = useState(false)
  const [adapted,setAdapted] = useState<MigrationAdaptation|null>(null)
  // Changing the key remounts the file input, which is the only way to clear it.
  const [inputKey,setInputKey] = useState(0)
  const name = fileName.trim()
  const validName = isValidMigrationFileName(name)

  async function paste(){
    if (pasting || uploading || adapting) return
    setPasting(true); setMsg(''); setAdapted(null)
    try {
      const text = await navigator.clipboard.readText()
      if (text.trim()) setSql(text)
      else setMsg('The clipboard is empty. Copy a SQL script and try again.')
    } catch {
      setMsg('Clipboard access failed. Paste into the SQL script field with Ctrl+V or your browser’s Paste command.')
    } finally {
      setPasting(false)
      editor.current?.focus()
    }
  }

  async function choose(next: File | null) {
    setFile(next); setMsg(''); setPreview(''); setAdapted(null)
    if (!next) return
    try { setPreview(await next.text()) }
    catch { setMsg('Could not read the selected SQL file for preview.') }
  }

  async function send(){
    if (uploading || pasting || adapting) return
    if (source === 'file' && !file){ setMsg('Pick a .sql file'); return }
    if (source === 'paste' && (!validName || !sql.trim())){ setMsg('Enter a valid .sql file name and a SQL script.'); return }
    setUploading(true); setMsg('')
    const fd = new FormData()
    fd.append('file', source === 'paste' ? new File([sql], name, { type: 'application/sql' }) : file!)
    try {
      const r = await workspaceFetch('/api/migrations/upload',{ method:'POST', body: fd })
      if(r.ok){
        const j = await r.json()
        // The upload is done: drop the picked file and its preview so a stale
        // script can't be re-sent or mistaken for the next one.
        setFile(null); setPreview(''); setSql(''); setFileName(newFileName()); setInputKey(k => k + 1); setAdapted(null)
        setMsg(`Uploaded: ${j.file}. It is now available for deployment.`)
        onUploaded?.({ file: j.file, version: j.version })
      } else {
        setMsg((await r.text()) || 'Upload failed')
      }
    } catch {
      setMsg('Upload failed. Check your connection and try again.')
    } finally {
      setUploading(false)
    }
  }

  // Rewrites internal transactions and a leading USE so the script deploys. A picked file is
  // adapted into the editor, where it can be reviewed and edited before it is saved.
  async function adapt(){
    const text = source === 'paste' ? sql : preview
    if (adapting || uploading || pasting || !text.trim()) return
    setAdapting(true); setMsg(''); setAdapted(null)
    try {
      const result = await adaptMigration(text, source === 'paste' ? name : file?.name, engine)
      setSql(result.sql); setAdapted(result)
      if (source === 'file' && file){ setFileName(file.name); setSource('paste') }
    } catch (e) {
      setMsg(e instanceof Error && e.message ? e.message : 'Could not adapt the script. Try again.')
    } finally {
      setAdapting(false)
    }
  }

  function downloadTemplate() {
    const blob = new Blob([migrationTemplate], { type: 'application/sql;charset=utf-8' })
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = url
    link.download = '0001_describe_change.sql'
    document.body.appendChild(link)
    link.click()
    link.remove()
    URL.revokeObjectURL(url)
  }

  return (
    <section className="upload-migration">
      <h3>Add a SQL migration</h3>
      <p className="hint">Upload a file or paste SQL to review before adding it to the migration set. Use the template’s Up/Down markers to include rollback. Plain SQL is a one-way migration.</p>
      <MigrationEngineCheck engine={engine} disabled={uploading || pasting || adapting} onChange={next=>{setEngine(next);setAdapted(null)}} />
      <fieldset className="upload-source" disabled={uploading || pasting || adapting}>
        <legend>Migration source</legend>
        <label><input type="radio" name={`${id}-source`} checked={source === 'file'} onChange={() => { setSource('file'); setMsg(''); setAdapted(null) }} />Upload file</label>
        <label><input type="radio" name={`${id}-source`} checked={source === 'paste'} onChange={() => { setSource('paste'); setMsg(''); setAdapted(null) }} />Paste SQL</label>
      </fieldset>
      {source === 'paste' && <div className="upload-paste">
        <label htmlFor={`${id}-name`}>Migration file name</label>
        <input id={`${id}-name`} className="input" value={fileName} disabled={uploading} onChange={e => { setFileName(e.target.value); setMsg('') }} aria-describedby={`${id}-name-hint`} aria-invalid={!validName} />
        <p id={`${id}-name-hint`} className="hint">Use a unique .sql file name, for example 0003_add_email.sql. The text before the first underscore is its version.</p>
        {!validName && <p className="error-message">Enter a file name ending in .sql without paths or special filename characters.</p>}
        <div className="upload-script-heading">
          <label htmlFor={`${id}-sql`}>SQL script</label>
          <button className="btn nav-button" type="button" onClick={paste} disabled={uploading || pasting || adapting}>{pasting ? 'Pasting…' : 'Paste from clipboard'}</button>
        </div>
        <textarea ref={editor} id={`${id}-sql`} className="textarea upload-sql" rows={12} spellCheck={false} value={sql} disabled={uploading} readOnly={pasting || adapting} onChange={e => { setSql(e.target.value); setMsg(''); setAdapted(null) }} aria-describedby={`${id}-sql-hint`} />
        <p id={`${id}-sql-hint`} className="hint">Paste with Ctrl+V or use Paste from clipboard, then review and edit the script before saving.</p>
      </div>}
      <div className="upload-controls">
        <input key={inputKey} className="file" type='file' accept='.sql' hidden={source !== 'file'} disabled={uploading} aria-label="SQL migration file" onChange={e=>choose(e.target.files?.[0]||null)} />
        <button className="btn" type="button" onClick={send} disabled={uploading || pasting || adapting || (source === 'file' ? !file : !validName || !sql.trim())}>{uploading ? 'Uploading…' : source === 'paste' ? 'Save migration' : 'Upload migration'}</button>
        <button className="btn nav-button" type="button" onClick={adapt} disabled={uploading || pasting || adapting || !(source === 'paste' ? sql : preview).trim()}>{adapting ? 'Checking…' : engine === 'sqlserver' ? 'Adapt for deployment' : 'Check for deployment'}</button>
        <button className="btn nav-button" type="button" onClick={downloadTemplate} disabled={uploading || adapting}>Download template</button>
      </div>
      {uploading && <OperationLoader message="Uploading migration…" compact />}
      {adapted && <MigrationAdaptationResult result={adapted} />}
      {source === 'file' && preview && <pre className="sql-code upload-preview"><SqlCode sql={preview} /></pre>}
      {msg && <p role={msg.startsWith('Uploaded:') ? 'status' : 'alert'} className={msg.startsWith('Uploaded:') ? 'success-message' : 'error-message'}>{msg}</p>}
    </section>
  )
}
