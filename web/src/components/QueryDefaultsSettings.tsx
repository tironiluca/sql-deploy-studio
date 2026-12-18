import { useEffect, useState } from 'react'
import { listTargets, type Target } from '../api'
import { errorMessage } from '../errors'
import { useSqlPreferences } from '../sql/preferences'
import { withDefaultConnection } from '../sql/queryDefaults'
import { useWorkspace } from '../workspace'
import { connectionDescription } from './QueryConnectionExplorer'

// The Query page toolbar toggles change one session; these decide how a new session starts.
export default function QueryDefaultsSettings() {
  const { preferences, setPreferences, accountReady } = useSqlPreferences()
  const { session } = useWorkspace()
  const [targets, setTargets] = useState<Target[]>()
  const [error, setError] = useState('')
  useEffect(() => {
    let active = true
    listTargets().then(items => { if (active) setTargets(Array.isArray(items) ? items : []) })
      .catch(e => { if (active) setError(errorMessage(e, 'Could not load connections.')) })
    return () => { active = false }
  }, [])
  const query = preferences.query
  const saved = query.defaultConnections[session.workspaceId] ?? ''
  const workspaceName = session.workspaces.find(workspace => workspace.id === session.workspaceId)?.name ?? 'this workspace'
  return <section className="settings-section">
    <h3>Query defaults</h3>
    <p className="hint">How a new Query session starts. The toolbar toggles on the Query page change only the current session.</p>
    <div className="settings-field">
      <label htmlFor="settings-default-connection">Default connection in {workspaceName}</label>
      <select id="settings-default-connection" className="select" value={targets?.some(target => target.id === saved) ? saved : ''} disabled={!accountReady || !targets}
        onChange={e => setPreferences(current => ({ ...current, query: withDefaultConnection(current.query, session.workspaceId, e.target.value || undefined) }))}>
        <option value="">First available connection</option>
        {[...(targets ?? [])].sort((a, b) => a.name.localeCompare(b.name)).map(target => <option key={target.id} value={target.id}>{connectionDescription(target)}</option>)}
      </select>
      <p className="hint">Remembered separately for each workspace. If the connection is removed or you lose access, the first connection is used.</p>
      {error && <p role="alert">{error}</p>}
    </div>
    <label className="schema-toggle">
      <input type="checkbox" checked={query.wordWrap} disabled={!accountReady}
        onChange={e => setPreferences(current => ({ ...current, query: { ...current.query, wordWrap: e.target.checked } }))} />
      Wrap long lines in the SQL editor
    </label>
    <label className="schema-toggle">
      <input type="checkbox" checked={query.keepHistory} disabled={!accountReady}
        onChange={e => setPreferences(current => ({ ...current, query: { ...current.query, keepHistory: e.target.checked } }))} />
      Keep my last 100 queries (SQL text without result rows)
    </label>
  </section>
}
