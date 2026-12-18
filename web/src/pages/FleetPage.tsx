import { useState } from 'react'
import FleetStatus from './fleet/FleetStatus'
import FleetDrift from './fleet/FleetDrift'
import FleetVerify from './fleet/FleetVerify'
import DriftPolicies from './fleet/DriftPolicies'
import Impact from './fleet/Impact'

const tabs = [
  { id: 'status', label: 'Migration status' },
  { id: 'drift', label: 'Schema drift' },
  { id:'policies',label:'Drift policies'},
  { id:'impact',label:'Dependencies and impact'},
  { id: 'verify', label: 'Verify migration' },
] as const
type TabId = typeof tabs[number]['id']

export default function FleetPage({ onDeployVersions }: { onDeployVersions?: (versions: string[]) => void }) {
  const [tab, setTab] = useState<TabId>('status')
  return <div className="card fleet-page">
    <h2>Fleet</h2>
    <p className="hint">See every connection at a glance: what has been applied, what has drifted from the standard, and whether a migration can be undone.</p>
    <div className="fleet-tabs" role="tablist" aria-label="Fleet views">
      {tabs.map(item => <button key={item.id} role="tab" id={`fleet-tab-${item.id}`} aria-selected={tab === item.id} aria-controls={`fleet-panel-${item.id}`}
        className={`btn nav-button ${tab === item.id ? 'active' : ''}`} onClick={() => setTab(item.id)}>{item.label}</button>)}
    </div>
    <div role="tabpanel" id={`fleet-panel-${tab}`} aria-labelledby={`fleet-tab-${tab}`}>
      {tab === 'status' && <FleetStatus onDeployVersions={onDeployVersions} />}
      {tab === 'drift' && <FleetDrift />}
      {tab === 'policies' && <DriftPolicies/>}
      {tab === 'impact' && <Impact/>}
      {tab === 'verify' && <FleetVerify />}
    </div>
  </div>
}
