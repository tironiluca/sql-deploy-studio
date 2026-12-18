import { useAppPreferences } from '../appPreferences'
import { useWorkspace } from '../workspace'
import { isAppPage, navigationGroups } from './AppNavigation'

// Both choices are saved to the account, so they follow the user between browsers.
export default function GeneralSettings() {
  const { preferences, setPreferences, ready, error } = useAppPreferences()
  const { session } = useWorkspace()
  const startPage = isAppPage(preferences.startPage) ? preferences.startPage : 'targets'
  const defaultWorkspace = session.workspaces.some(workspace => workspace.id === preferences.defaultWorkspace) ? preferences.defaultWorkspace : ''
  return <section className="settings-section">
    <h3>Start up</h3>
    <p className="hint">Choose where SQL Deploy opens. These are saved to your account and follow you between browsers.</p>
    {error && <p role="alert">{error}</p>}
    <div className="settings-field">
      <label htmlFor="settings-start-page">Start page</label>
      <select id="settings-start-page" className="select" value={startPage} disabled={!ready}
        onChange={e => setPreferences(current => ({ ...current, startPage: e.target.value }))}>
        {navigationGroups.map(group => <optgroup key={group.label} label={group.label}>
          {group.items.map(item => <option key={item.id} value={item.id}>{item.label}</option>)}
        </optgroup>)}
      </select>
      <p className="hint">Opened when the address does not name a page. A bookmarked page still opens as bookmarked.</p>
    </div>
    <div className="settings-field">
      <label htmlFor="settings-default-workspace">Default workspace</label>
      <select id="settings-default-workspace" className="select" value={defaultWorkspace} disabled={!ready}
        onChange={e => setPreferences(current => ({ ...current, defaultWorkspace: e.target.value }))}>
        <option value="">Automatic (your personal workspace)</option>
        {session.workspaces.map(workspace => <option key={workspace.id} value={workspace.id}>{workspace.name}</option>)}
      </select>
      <p className="hint">Opened after you sign in. Switching workspace from the header does not change it.</p>
    </div>
  </section>
}
