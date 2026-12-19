import { useEffect, useState } from 'react'
import { engineNames } from '../../connections'
import * as api from '../../api'
import OperationLoader from '../../components/OperationLoader'
import { verifyCandidates } from '../../fleet'
import { errorMessage } from '../../errors'

const stepSymbol: Record<api.VerifyStep['status'], string> = { Passed: '✓', Failed: '✗', Skipped: '–', Info: 'ℹ' }

export default function FleetVerify() {
  const [targets, setTargets] = useState<api.Target[]>([])
  const [allowedTags, setAllowedTags] = useState<string[]>(['SCRATCH', 'SANDBOX', 'VERIFY'])
  const [migrations, setMigrations] = useState<api.MigrationFile[]>([])
  const [scratchId, setScratchId] = useState('')
  const [versions, setVersions] = useState<string[]>([])
  const [confirmed, setConfirmed] = useState(false)
  const [running, setRunning] = useState(false)
  const [result, setResult] = useState<api.MigrationVerification>()
  const [error, setError] = useState('')

  useEffect(() => {
    let active = true
    Promise.all([api.listTargets(), api.listMigrations(), api.getVerifySettings().catch(() => undefined)]).then(([t, m, settings]) => {
      if (!active) return
      setTargets(t); setMigrations(m)
      if (settings?.allowedTags?.length) setAllowedTags(settings.allowedTags)
    }).catch(e => { if (active) setError(errorMessage(e)) })
    return () => { active = false }
  }, [])

  const candidates = verifyCandidates(targets, allowedTags)
  const scratch = candidates.find(t => t.id === scratchId)
  const canRun = !!scratch && versions.length > 0 && confirmed && !running

  async function run() {
    if (!scratch) return
    setRunning(true); setError(''); setResult(undefined)
    try { setResult(await api.verifyMigrations(scratch.id, versions)) }
    catch (e) { setError(errorMessage(e)) }
    finally { setRunning(false) }
  }
  const toggle = (version: string, checked: boolean) => { setVersions(current => checked ? [...new Set([...current, version])] : current.filter(v => v !== version)); setResult(undefined) }

  return <section aria-labelledby="fleet-verify-heading">
    <h3 id="fleet-verify-heading">Verify a migration round trip</h3>
    <p className="hint">Applies the selected migrations to a scratch database, runs their Down scripts, and compares the visible schema before and after the round trip. Review database-specific SQL first. This check covers captured object types and excludes row data.</p>
    <div className="verify-warning" role="note">
      <strong>This really changes the scratch database.</strong> It only runs on a connection tagged {allowedTags.join(' or ')}. Pick a copy that is safe to modify (Clone Database makes one), and one that does not already have the selected migrations.
    </div>
    {error && <p className="error-message" role="alert">{error}</p>}
    <div className="fleet-toolbar">
      <label>Scratch connection <select className="select" value={scratchId} onChange={event => { setScratchId(event.target.value); setConfirmed(false); setResult(undefined) }}>
        <option value="">Choose a scratch connection…</option>
        {candidates.map(t => <option key={t.id} value={t.id}>{t.name}{t.engine && t.engine !== 'sqlserver' ? ' · ' + engineNames[t.engine] : ''}</option>)}
      </select></label>
    </div>
    {!candidates.length && targets.length > 0 && <p className="hint">No connection is tagged {allowedTags.join(' or ')} yet. Add one of those tags to a connection that is safe to modify in Available Connections.</p>}
    <fieldset className="verify-migrations">
      <legend>Migrations to verify</legend>
      {!migrations.length && <p className="hint">There are no migration files.</p>}
      {migrations.map(m => <label key={m.version} className={`verify-migration ${m.hasDown ? '' : 'disabled'}`}>
        <input type="checkbox" disabled={!m.hasDown || running} checked={versions.includes(m.version)} onChange={event => toggle(m.version, event.target.checked)} />
        <strong>{m.version}</strong> <span className="hint">{m.file}</span>{!m.hasDown && <span className="badge">no Down script</span>}
      </label>)}
    </fieldset>
    <label className="schema-toggle verify-confirm"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} />
      I understand this applies and rolls back {versions.length || 'the selected'} migration{versions.length === 1 ? '' : 's'} on {scratch ? <strong>{scratch.name}</strong> : 'the scratch connection'}.</label>
    <div className="button-row"><button className="btn" disabled={!canRun} onClick={() => void run()}>{running ? 'Verifying…' : 'Verify Up and Down'}</button></div>
    {running && <OperationLoader message="Applying, rolling back and comparing on the scratch connection…" />}
    {result && <section className={`verify-result ${result.passed ? 'passed' : 'failed'}`} aria-label="Verification result" aria-live="polite">
      <h4>{result.passed ? '✓ Down restores the schema' : '✗ Verification failed'} <span className="hint">on {result.scratchTargetName}</span></h4>
      <ol className="verify-steps">{result.steps.map((step, index) => <li key={index} className={step.status}>
        <span className="verify-step-symbol" aria-hidden="true">{stepSymbol[step.status]}</span>
        <span><strong>{step.name}</strong> <span className="hint">({step.status})</span>{step.detail && <span className="verify-step-detail">{step.detail}</span>}</span>
      </li>)}</ol>
      {result.differences.length > 0 && <>
        <h5>What differs after Down</h5>
        <ul className="fleet-object-list">{result.differences.map(d => <li key={d.key}><code>{d.key.split('|').slice(0, 3).join(' · ')}</code> — {d.status}</li>)}</ul>
      </>}
      {result.log.length > 0 && <details><summary>Execution log ({result.log.length} lines)</summary><pre className="log">{result.log.join('\n')}</pre></details>}
    </section>}
  </section>
}
