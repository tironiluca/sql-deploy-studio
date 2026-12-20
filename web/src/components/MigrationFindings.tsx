import { useEffect, useState } from 'react'
import * as api from '../api'
import type { DatabaseEngine } from '../connections'
import { countBySeverity, sortFindings } from '../fleet'

const severityText: Record<api.MigrationFinding['severity'], string> = { High: 'High risk', Warning: 'Warning', Info: 'Note' }

// One migration's static-check findings. Advisory only: nothing here blocks a deployment.
export function FindingsList({ findings }: { findings: api.MigrationFinding[] }) {
  if (!findings.length) return <p className="hint finding-none">No risky statements found.</p>
  return <ul className="finding-list">
    {sortFindings(findings).map((finding, index) => <li key={index}>
      <span className={`finding-badge ${finding.severity}`}>{severityText[finding.severity]}</span>
      {finding.line != null && <span className="finding-line">line {finding.line}</span>}
      <span>{finding.message}</span>
    </li>)}
  </ul>
}

export function FindingsSummary({ findings }: { findings: api.MigrationFinding[] }) {
  const counts = countBySeverity(findings)
  if (!findings.length) return <span className="hint">No findings</span>
  return <span className="finding-counts">
    {counts.High > 0 && <span className="finding-badge High">{counts.High} high</span>}
    {counts.Warning > 0 && <span className="finding-badge Warning">{counts.Warning} warning{counts.Warning === 1 ? '' : 's'}</span>}
    {counts.Info > 0 && <span className="finding-badge Info">{counts.Info} note{counts.Info === 1 ? '' : 's'}</span>}
  </span>
}

// The checks for the migrations about to be deployed. Loads quietly: if the
// service cannot be reached the deployment can still go ahead without them.
export function useMigrationChecks(versions: string[], reloadKey = 0, engine: DatabaseEngine = 'sqlserver') {
  const key = JSON.stringify([[...versions].sort(), reloadKey, engine])
  const [result, setResult] = useState<{ key: string, items: api.MigrationLint[], error: boolean }>()

  useEffect(() => {
    if (!versions.length) return
    let active = true
    api.lintMigrations(versions, engine).then(list => { if (active) setResult({ key, items: Array.isArray(list) ? list : [], error: false }) })
      .catch(() => { if (active) setResult({ key, items: [], error: true }) })
    return () => { active = false }
    // `key` stands for the contents of `versions`, which is a new array every render.
  }, [key])

  return { key, items: versions.length && result?.key === key ? result.items : [], loading: !!versions.length && result?.key !== key, error: !!versions.length && result?.key === key && result.error }
}

export function MigrationChecks({ items, loading = false, error = false }: { items: api.MigrationLint[], loading?: boolean, error?: boolean }) {

  const flagged = items.filter(item => item.findings.length > 0)
  return <section className="migration-checks" aria-label="Migration checks" aria-busy={loading}>
    <h4>Checks on the selected migrations</h4>
    {loading && !items.length && <p className="hint" role="status">Checking…</p>}
    {error && <p className="hint">Migration checks are unavailable. You can continue and review the SQL before approval.</p>}
    {!loading && !flagged.length && items.length > 0 && <p className="hint">No risky statements found in the {items.length} selected migration{items.length === 1 ? '' : 's'}.</p>}
    {flagged.map(item => <details key={item.version} className="migration-check" open={item.findings.some(finding => finding.severity === 'High')}>
      <summary><strong>{item.version}</strong> <span className="hint">{item.file}</span> <FindingsSummary findings={item.findings} /></summary>
      <FindingsList findings={item.findings} />
    </details>)}
    {flagged.length > 0 && <p className="hint">These checks are automatic and advisory: they point at statements worth a second look and never block a request.</p>}
  </section>
}

export default function SelectedMigrationChecks({ versions }: { versions: string[] }) {
  const checks = useMigrationChecks(versions)
  return versions.length ? <MigrationChecks {...checks} /> : null
}
