import { useEffect, useRef, useState } from 'react'
import { apiFetch, type MigrationFinding, type MigrationLint, type QueryParameter } from '../api'
import { parameterExample } from '../sql/parameterTypes'

export type PinnedReleaseSelection = {
  releaseId: string
  name: string
  versions: string[]
  parameters: Record<string, string | null>
  checks: MigrationLint[]
  ready: boolean
}
type ReleaseSummary = { id: string, name: string, sha256: string }
type ReleaseDocument = {
  parameters?: QueryParameter[]
  selectedVersions?: string[]
  migrations: { migration: { version: string, fileName: string }, findings?: MigrationFinding[] }[]
}

export default function PinnedReleasePicker({ onChange }: { onChange: (selection: PinnedReleaseSelection | undefined) => void }) {
  const [releases, setReleases] = useState<ReleaseSummary[]>([])
  const [loading, setLoading] = useState(true)
  const [reload, setReload] = useState(0)
  const [id, setId] = useState('')
  const [definitions, setDefinitions] = useState<QueryParameter[]>([])
  const [selection, setSelection] = useState<PinnedReleaseSelection>()
  const [error, setError] = useState('')
  const revision = useRef(0)

  useEffect(() => () => { revision.current++ }, [])

  useEffect(() => {
    let active = true
    setLoading(true); setError('')
    apiFetch('/api/releases').then(values => { if (active) setReleases(Array.isArray(values) ? values : []) })
      .catch(e => { if (active) setError((e as Error).message) })
      .finally(() => { if (active) setLoading(false) })
    return () => { active = false }
  }, [reload])

  async function choose(next: string) {
    const request = ++revision.current
    setId(next); setError(''); setDefinitions([]); setSelection(undefined)
    const pending = { releaseId: next, name: releases.find(r => r.id === next)?.name ?? next, versions: [], parameters: {}, checks: [], ready: false }
    onChange(next ? pending : undefined)
    if (!next) return
    try {
      const release: { document: ReleaseDocument } = await apiFetch(`/api/releases/${next}`)
      if (request !== revision.current) return
      const defs = release.document.parameters ?? []
      const versions = release.document.selectedVersions ?? release.document.migrations.map(m => m.migration.version)
      // Use findings frozen in the artifact, which may differ from today's drafts.
      const checks = release.document.migrations.filter(m => versions.includes(m.migration.version)).map(m => ({
        version: m.migration.version, file: m.migration.fileName, findings: m.findings ?? [],
      }))
      const ready = { ...pending, versions, checks, parameters: Object.fromEntries(defs.map(d => [d.name, d.required || d.identifier ? '' : null])), ready: true }
      setDefinitions(defs); setSelection(ready); onChange(ready)
    } catch (e) { if (request === revision.current) setError((e as Error).message) }
  }

  function updateParameters(parameters: Record<string, string | null>) {
    if (!selection) return
    const next = { ...selection, parameters }
    setSelection(next); onChange(next)
  }

  return <div className="deploy-release-picker" aria-busy={loading || (!!id && !selection && !error)}>
    <p className="hint">Deploy a saved release or pinned Git import. Its SQL and migration selection stay frozen.</p>
    <label className="deploy-field" htmlFor="deploy-release">Immutable release</label>
    <select id="deploy-release" className="select" value={id} disabled={loading} onChange={e => void choose(e.target.value)}>
      <option value="">{loading ? 'Loading releases…' : 'Choose a release…'}</option>
      {releases.map(r => <option key={r.id} value={r.id}>{r.name} · {r.sha256.slice(0, 12)}</option>)}
    </select>
    {!loading && !error && !releases.length && <p className="hint">No saved releases yet. Choose migration drafts in the previous step, or create a release in Migrations.</p>}
    {id && !selection && !error && <p className="hint" role="status">Loading frozen migrations and parameters…</p>}
    {selection && <p className="deploy-notice">{selection.versions.length} frozen migration{selection.versions.length === 1 ? '' : 's'} selected. Approval also freezes target profiles and supplied parameters.</p>}
    {!!definitions.length && <h4>Release parameters</h4>}
    {selection && definitions.map(d => <div key={d.name} className="deploy-release-parameter">
      <label>{d.name} <span className="hint">({d.type}{d.identifier ? ' identifier' : ''}{d.required ? ', required' : ''})</span>
        <input className="input" aria-label={`Release parameter ${d.name}`} value={selection.parameters[d.name] ?? ''} disabled={selection.parameters[d.name] === null} maxLength={d.identifier ? 128 : 4000} placeholder={parameterExample(d.type)} onChange={e => updateParameters({ ...selection.parameters, [d.name]: e.target.value })} />
      </label>
      {!d.required && !d.identifier && <label><input type="checkbox" checked={selection.parameters[d.name] === null} onChange={e => updateParameters({ ...selection.parameters, [d.name]: e.target.checked ? null : '' })} /> Use NULL</label>}
    </div>)}
    {!!definitions.length && <p className="hint">Keep secret values in credential profiles.</p>}
    {error && <div><p role="alert" className="error-message">{error}</p><button type="button" className="btn nav-button" onClick={() => id ? void choose(id) : setReload(n => n + 1)}>Retry releases</button></div>}
  </div>
}
