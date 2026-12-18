import type {DashboardScope} from '../dashboardStats'
import {headlineTiles,sandboxState,summarizeHealth,summarizeRuns} from '../dashboardStats'
import {CaptureRows,DriftBar,ExpiryMeters,HealthMatrix,Legend,MaintenanceTimeline,Panel,Records,RingGauge,RunStrip,StackedBar,StatTiles,StateChip} from './DashboardCharts'

const when=(value:string)=>new Date(value).toLocaleString()

export default function DashboardScopeView({scope,onOpen}:{scope:DashboardScope,onOpen:(page:string)=>void}){
  const now=scope.generatedAtUtc?Date.parse(scope.generatedAtUtc):Date.now(),runs=summarizeRuns(scope.recentRuns),health=summarizeHealth(scope.connections)
  return <section className="dash-scope" aria-label={`Dashboard for ${scope.name}`}><h3>{scope.name}</h3>
    <StatTiles tiles={headlineTiles(scope)}/>
    {Object.values(scope.truncated).some(Boolean)&&<p className="hint">Some collections are bounded. Open the detailed pages for additional records.</p>}
    <div className="dash-grid">
      <Panel title="Recent runs" wide>
        {scope.recentRuns.length?<div className="dash-runs-body"><RingGauge rate={runs.rate} finished={runs.finished}/><div className="dash-runs-main"><StackedBar slices={runs.slices} label="Recent run outcomes"/><Legend slices={runs.slices}/><RunStrip runs={scope.recentRuns}/></div></div>:<p className="hint">No runs yet.</p>}
        <Records summary="Run records"><ul>{scope.recentRuns.map(d=><li key={d.id}>{d.mode} · {d.status} · {d.requestedBy} · {when(d.createdAtUtc)}</li>)}</ul></Records>
        <button className="btn nav-button" onClick={()=>onOpen('history')}>Open history in {scope.name}</button>
      </Panel>
      {!!scope.approvals.length&&<Panel title="Approvals" tone="warn">
        <ul className="dash-rows">{scope.approvals.map(d=><li key={d.id}><span className="dash-badge">{d.mode}</span>{d.requestedBy} · {when(d.createdAtUtc)}</li>)}</ul>
        <button className="btn nav-button" onClick={()=>onOpen('approvals')}>Open approvals in {scope.name}</button>
      </Panel>}
      {!!scope.failedChecks.length&&<Panel title="Failed validation" tone="err">
        <ul className="dash-rows">{scope.failedChecks.map(c=><li key={c.id}><span className="dash-chip-symbol dash-tone-err" aria-hidden="true">✕</span>{c.assertionId} · {c.phase} · {c.status}</li>)}</ul>
      </Panel>}
      {!!scope.connections.length&&<Panel title="Last connection health">
        <StackedBar slices={health.slices} label="Credential profile health"/><Legend slices={health.slices}/>
        <HealthMatrix connections={scope.connections}/>
      </Panel>}
      {!!scope.expiringCredentials.length&&<Panel title="Credential lifecycle" tone={scope.expiringCredentials.some(p=>p.expired)?'err':'warn'}>
        <ExpiryMeters credentials={scope.expiringCredentials} now={now}/>
      </Panel>}
      {!!scope.maintenance.length&&<Panel title="Maintenance and freezes" wide>
        <MaintenanceTimeline maintenance={scope.maintenance} now={now}/>
        <Records summary="Window records">{scope.maintenance.map(p=><div key={p.environment}><strong>{p.environment || 'Unassigned environment'}</strong><ul>{p.maintenanceWindows.map((w,i)=><li key={`w${i}`}>Window: {when(w.startUtc)} → {when(w.endUtc)}</li>)}{p.freezes.map((w,i)=><li key={`f${i}`}>Freeze: {when(w.startUtc)} → {when(w.endUtc)}</li>)}</ul></div>)}</Records>
      </Panel>}
      {!!scope.captures.length&&<Panel title="Polling captures">
        <CaptureRows captures={scope.captures}/>
        <button className="btn nav-button" onClick={()=>onOpen('schemaPolling')}>Open Git Sync in {scope.name}</button>
      </Panel>}
      {!!scope.driftSignals.length&&<Panel title="Observed out-of-band drift" tone="warn">
        <ul className="dash-rows">{scope.driftSignals.map(d=><DriftBar key={d.id} signal={d}/>)}</ul>
      </Panel>}
      {!!scope.staleSnapshots.length&&<Panel title="Saved captures older than 48 hours" tone="warn">
        <ul className="dash-rows">{scope.staleSnapshots.map(s=><li key={s.id}>{s.sourceTargetName} · {s.environment} · {when(s.createdAtUtc)}</li>)}</ul>
      </Panel>}
      {!!scope.sandboxes.length&&<Panel title="Sandboxes">
        <ul className="dash-rows">{scope.sandboxes.map(j=><li key={j.id}><StateChip state={sandboxState(j)}>{j.status}{j.quarantined?' · quarantined':''} · {j.phase}</StateChip></li>)}</ul>
      </Panel>}
    </div>
  </section>
}
