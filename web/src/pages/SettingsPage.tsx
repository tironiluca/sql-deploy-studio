import { useMemo, useState } from 'react'
import { useSqlPreferences, type QueryFontSize, type SqlHighlightTheme, type SqlIndentStyle } from '../sql/preferences'
import { SqlCode } from '../sql/highlight'
import { formatSql } from '../sql/format'
import type { KeywordCase } from 'sql-formatter'
import AppearanceSettings from '../theme/AppearanceSettings'
import WorkspaceSettings from '../components/WorkspaceSettings'
import RepositoryCredentials from '../components/RepositoryCredentials'
import { normalizeSqlPreferences } from '../sql/preferences'
import NotificationSettings from '../components/NotificationSettings'
import AutomationSettings from '../components/AutomationSettings'
import BackupRetentionSettings from '../components/BackupRetentionSettings'
import GeneralSettings from '../components/GeneralSettings'
import QueryDefaultsSettings from '../components/QueryDefaultsSettings'
import { errorLine } from '../errors'

const themes: Array<[SqlHighlightTheme, string]> = [
  ['ocean', 'Ocean (default)'],
  ['sunset', 'Sunset'],
  ['mono', 'Mono'],
  ['highContrast', 'High contrast'],
]
const queryFontSizes: Array<[QueryFontSize, string]> = [
  ['small', 'Small'],
  ['medium', 'Medium (default)'],
  ['large', 'Large'],
]
const keywordCases: Array<[KeywordCase, string]> = [['upper', 'UPPER'], ['lower', 'lower'], ['preserve', 'Preserve as typed']]
const indentStyles: Array<[SqlIndentStyle, string]> = [
  ['standard', 'Standard'],
  ['tabularLeft', 'Tabular (left)'],
  ['tabularRight', 'Tabular (right)'],
  ['leadingCommaAlias', 'Standard, leading commas + alias = value'],
]
const sections = [
  ['general', 'General'],
  ['appearance', 'Appearance'],
  ['sql', 'SQL editor'],
  ['projects', 'Projects and sharing'],
  ['credentials', 'Repository credentials'],
  ['maintenance','Backup and retention'],
  ['notifications', 'Notifications'],
  ['automation','CI automation'],
] as const
type SettingsSection = typeof sections[number][0]

const sampleSql = `-- Sample query used to preview your preferences
select o.OrderId, o.OrderDate, c.Name as CustomerName, sum(l.Quantity * l.UnitPrice) as Total
from dbo.Orders o
join dbo.Customers c on c.CustomerId = o.CustomerId
join dbo.OrderLines l on l.OrderId = o.OrderId
where o.OrderDate >= @startDate and o.Status <> 'Cancelled'
group by o.OrderId, o.OrderDate, c.Name
order by o.OrderDate desc`

export default function SettingsPage() {
  const [section, setSection] = useState<SettingsSection>('general')
  const [importMessage,setImportMessage]=useState('')
  const { preferences, setPreferences, resetPreferences, accountError, accountReady } = useSqlPreferences()

  const { previewSql, formatError } = useMemo(() => {
    try { return { previewSql: formatSql(sampleSql, preferences.format), formatError: '' } }
    catch (e) { return { previewSql: sampleSql, formatError: errorLine(e, 'Could not format the preview.') } }
  }, [preferences.format])

  return (
    <div className="card settings-page">
      <h2>Settings</h2>
      <p className="hint">Manage sharing, credentials, appearance, SQL editor preferences, and notifications. Personal preferences are saved to your account and follow you between browsers.</p>

      {accountError && <p role="alert">{accountError}</p>}
      {!accountReady && <p role="status">Loading account settings…</p>}
      <div className="settings-navigation" role="tablist" aria-label="Settings sections">
        {sections.map(([id, label], index) => <button key={id} id={`settings-tab-${id}`} type="button" role="tab"
          className={`btn nav-button${section === id ? ' active' : ''}`} aria-selected={section === id} aria-controls={`settings-panel-${id}`}
          tabIndex={section === id ? 0 : -1} onClick={() => setSection(id)} onKeyDown={event => {
            const next = event.key === 'ArrowRight' ? (index + 1) % sections.length
              : event.key === 'ArrowLeft' ? (index + sections.length - 1) % sections.length
              : event.key === 'Home' ? 0 : event.key === 'End' ? sections.length - 1 : undefined
            if (next === undefined) return
            event.preventDefault()
            setSection(sections[next][0])
            document.getElementById(`settings-tab-${sections[next][0]}`)?.focus()
          }}>{label}</button>)}
      </div>
      <div id="settings-panel-general" className="settings-panel" role="tabpanel" aria-labelledby="settings-tab-general" hidden={section !== 'general'}><GeneralSettings /></div>
      <div id="settings-panel-projects" className="settings-panel" role="tabpanel" aria-labelledby="settings-tab-projects" hidden={section !== 'projects'}><WorkspaceSettings /></div>
      <div id="settings-panel-automation" className="settings-panel" role="tabpanel" aria-labelledby="settings-tab-automation" hidden={section !== 'automation'}><AutomationSettings/></div>
      <div id="settings-panel-credentials" className="settings-panel" role="tabpanel" aria-labelledby="settings-tab-credentials" hidden={section !== 'credentials'}><RepositoryCredentials /></div>
      <div id="settings-panel-maintenance" className="settings-panel" role="tabpanel" aria-labelledby="settings-tab-maintenance" hidden={section !== 'maintenance'}><BackupRetentionSettings/></div>
      <div id="settings-panel-notifications" className="settings-panel" role="tabpanel" aria-labelledby="settings-tab-notifications" hidden={section !== 'notifications'}>
        <section className="settings-section"><h3>Notifications</h3><NotificationSettings /></section>
      </div>
      <div id="settings-panel-appearance" className="settings-panel" role="tabpanel" aria-labelledby="settings-tab-appearance" hidden={section !== 'appearance'}>
        <section className="settings-section settings-appearance"><h3>Appearance</h3><AppearanceSettings /></section>
      </div>
      <div id="settings-panel-sql" className="settings-panel settings-sql" role="tabpanel" aria-labelledby="settings-tab-sql" hidden={section !== 'sql'}>
      <button className="btn nav-button" disabled={!accountReady} onClick={()=>{try{const raw=localStorage.getItem('sqlDeploy.sqlPreferences.v1'); if(raw){setPreferences(normalizeSqlPreferences(JSON.parse(raw)));setImportMessage('Browser SQL preferences imported into your account.')}else setImportMessage('No legacy browser preferences found.')}catch{setImportMessage('Could not import browser preferences.')}}}>Import legacy browser SQL preferences</button>
      {importMessage && <p role="status">{importMessage}</p>}

      {section === 'sql' && <QueryDefaultsSettings />}

      <section className="settings-section">
        <h3>Syntax highlighting</h3>
        <label className="schema-toggle">
          <input type="checkbox" checked={preferences.highlightEnabled} onChange={e => setPreferences(current => ({ ...current, highlightEnabled: e.target.checked }))} />
          Highlight SQL keywords, strings, comments and identifiers
        </label>
        <div className="settings-field">
          <label htmlFor="settings-theme">Color theme</label>
          <select id="settings-theme" className="select" value={preferences.theme} disabled={!preferences.highlightEnabled}
            onChange={e => setPreferences(current => ({ ...current, theme: e.target.value as SqlHighlightTheme }))}>
            {themes.map(([value, text]) => <option key={value} value={value}>{text}</option>)}
          </select>
        </div>
      </section>

      <section className="settings-section">
        <h3>Query workspace font size</h3>
        <p className="hint">Adjusts text size across the Query page: the object explorer, the SQL editor, and the results grid.</p>
        <div className="settings-field">
          <label htmlFor="settings-query-font-size">Font size</label>
          <select id="settings-query-font-size" className="select" value={preferences.queryFontSize}
            onChange={e => setPreferences(current => ({ ...current, queryFontSize: e.target.value as QueryFontSize }))}>
            {queryFontSizes.map(([value, text]) => <option key={value} value={value}>{text}</option>)}
          </select>
        </div>
      </section>

      <section className="settings-section settings-formatting">
        <h3>Formatting</h3>
        <div className="settings-grid">
          <div className="settings-field">
            <label htmlFor="settings-keyword-case">Keyword case</label>
            <select id="settings-keyword-case" className="select" value={preferences.format.keywordCase}
              onChange={e => setPreferences(current => ({ ...current, format: { ...current.format, keywordCase: e.target.value as KeywordCase } }))}>
              {keywordCases.map(([value, text]) => <option key={value} value={value}>{text}</option>)}
            </select>
          </div>
          <div className="settings-field">
            <label htmlFor="settings-indent-style">Indent style</label>
            <select id="settings-indent-style" className="select" value={preferences.format.indentStyle}
              onChange={e => setPreferences(current => ({ ...current, format: { ...current.format, indentStyle: e.target.value as SqlIndentStyle } }))}>
              {indentStyles.map(([value, text]) => <option key={value} value={value}>{text}</option>)}
            </select>
          </div>
          <div className="settings-field">
            <label htmlFor="settings-indent-size">{preferences.format.useTabs ? 'Tab width' : 'Indent size'}</label>
            <input id="settings-indent-size" className="input" type="number" min={1} max={8} value={preferences.format.indentSize}
              onChange={e => setPreferences(current => ({ ...current, format: { ...current.format, indentSize: Math.min(8, Math.max(1, Number(e.target.value) || 1)) } }))} />
          </div>
          <label className="schema-toggle settings-tabs-toggle">
            <input type="checkbox" checked={preferences.format.useTabs}
              onChange={e => setPreferences(current => ({ ...current, format: { ...current.format, useTabs: e.target.checked } }))} />
            Use tabs instead of spaces
          </label>
        </div>
        <button className="btn nav-button" type="button" onClick={resetPreferences} style={{ marginTop: 12 }}>Reset all preferences to defaults</button>
      </section>

      <section className="settings-section settings-preview-section">
        <h3>Preview</h3>
        <p className="hint">Updates live as you change the options above. This is what SQL will look like across Query, Approvals, Schema Compare and migration uploads.</p>
        {formatError && <p className="error-message">{formatError}</p>}
        <pre className="sql-code settings-preview"><SqlCode sql={previewSql} /></pre>
      </section>
      </div>
    </div>
  )
}
