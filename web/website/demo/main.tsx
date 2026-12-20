import React, { useEffect, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { compareInventory, engines, environments, initialRollout, migrationScript, presets, querySql, rolloutTransition, schemaDefinition } from './demoModel'
import type { Engine, Environment, Preset, RolloutAction, RolloutState } from './demoModel'

const sections = [
  { id:'query', label:'Query comparison', icon:'↔' },
  { id:'schema', label:'Schema comparison', icon:'±' },
  { id:'rollout', label:'Reviewed rollout', icon:'↗' },
  { id:'fleet', label:'Fleet overview', icon:'▤' },
] as const
type Section = typeof sections[number]['id']
function currentSection():Section {
  const hash = location.hash.slice(1)
  return sections.find(section => section.id === hash)?.id ?? 'query'
}

function EnvironmentSelect({ label, value, onChange }: { label:string; value:Environment; onChange:(value:Environment)=>void }) {
  return <label>{label}<select value={value} onChange={event => onChange(event.target.value as Environment)}>{environments.map(env => <option key={env}>{env}</option>)}</select></label>
}

function QueryPanel({ engine }: { engine:Engine }) {
  const [baseline, setBaseline] = useState<Environment>('Development')
  const [candidate, setCandidate] = useState<Environment>('Testing')
  const [preset, setPreset] = useState<Preset>('All inventory')
  const [ran, setRan] = useState(false)
  const [showUnchanged, setShowUnchanged] = useState(false)
  const result = compareInventory(baseline, candidate, preset)
  function change<T>(setter:(value:T)=>void, value:T) { setter(value); setRan(false) }
  const descriptions = { added:'Added', removed:'Removed', changed:'Changed', unchanged:'Unchanged' } as const
  return <>
    <div className="panel-title"><div><h2>Compare query results</h2><p>Match sample inventory rows by ID and discover what changed between environments.</p></div><span className="pill neutral">Key: id</span></div>
    <div className="panel control-panel">
      <div className="controls query-controls">
        <EnvironmentSelect label="Baseline" value={baseline} onChange={v => change(setBaseline, v)} />
        <button className="swap button secondary" aria-label="Swap environments" onClick={() => { setBaseline(candidate); setCandidate(baseline); setRan(false) }}>⇄</button>
        <EnvironmentSelect label="Compared environment" value={candidate} onChange={v => change(setCandidate, v)} />
        <label>Sample query<select value={preset} onChange={event => change(setPreset, event.target.value as Preset)}>{presets.map(item => <option key={item}>{item}</option>)}</select></label>
      </div>
      <div className="code-heading"><span>Read-only SQL preview</span><span>{engine}</span></div>
      <pre className="sql-code"><code>{querySql(engine, preset)}</code></pre>
      <div className="panel-actions"><button className="button primary" disabled={baseline === candidate} onClick={() => setRan(true)}>Run comparison <span aria-hidden="true">→</span></button><span>{baseline === candidate ? 'Choose different environments.' : 'Runs on preloaded sample rows, never a database.'}</span></div>
    </div>
    {ran ? <section className="results" aria-label="Comparison results">
      <div className="count-grid">{(Object.keys(descriptions) as (keyof typeof descriptions)[]).map(kind => <div key={kind} className={'stat '+kind}><span>{descriptions[kind]}</span><strong aria-label={descriptions[kind]+' rows'}>{result.counts[kind]}</strong></div>)}</div>
      <div className="panel result-panel">
        <div className="result-header"><div><h3>Row differences</h3><p>{baseline} → {candidate} · matched on id</p></div><label className="check"><input type="checkbox" checked={showUnchanged} onChange={event => setShowUnchanged(event.target.checked)} /> Show unchanged</label></div>
        <p className="scroll-hint">Scroll the table to see both environments.</p>
        <div className="table-scroll" tabIndex={0} aria-label="Scrollable comparison results"><table><thead><tr><th>Status</th><th>ID</th><th>Item</th><th>{baseline} quantity</th><th>{candidate} quantity</th></tr></thead>
          <tbody>{result.rows.filter(row => row.kind !== 'unchanged' || showUnchanged).map(row => <tr key={String((row.left ?? row.right)?.[0])}><td><span className={'pill '+row.kind}>{descriptions[row.kind]}</span></td><td>{String((row.left ?? row.right)?.[0])}</td><td>{String((row.left ?? row.right)?.[1])}</td><td>{row.left ? String(row.left[2]) : '—'}</td><td className={row.kind === 'changed' ? 'changed-value' : undefined}>{row.right ? String(row.right[2]) : '—'}</td></tr>)}</tbody>
        </table></div>
        {!result.rows.some(row => row.kind !== 'unchanged' || showUnchanged) && <p className="empty" role="status">No differences in these sample rows.</p>}
      </div>
    </section> : <div className="empty panel"><h3>Ready to compare</h3><p>Run the sample to see added, removed and changed inventory rows.</p></div>}
  </>
}

function SchemaPanel({ engine, state }: { engine:Engine; state:RolloutState }) {
  const [target, setTarget] = useState<Environment>('Testing')
  const applied = state.applied.includes(target)
  return <>
    <div className="panel-title"><div><h2>Inspect schema drift</h2><p>Compare the desired release definition with an environment.</p></div><span className={'pill '+(applied?'unchanged':'changed')}>{applied?'In sync':'1 missing column'}</span></div>
    <div className="panel control-panel">
      <div className="controls"><div><span className="field-label">Reference</span><div className="static-field">Desired release schema</div></div><EnvironmentSelect label="Target environment" value={target} onChange={setTarget}/></div>
      <div className="code-grid">
        <div><div className="code-heading"><span>Expected schema</span><span>Release</span></div><pre className="sql-code"><code>{schemaDefinition(engine, true)}</code></pre></div>
        <div><div className="code-heading"><span>Current schema</span><span>{target}</span></div><pre className="sql-code"><code>{schemaDefinition(engine, applied)}</code></pre></div>
      </div>
    </div>
    <div className="panel migration-panel"><div className="result-header"><div><h3>{applied?'No pending schema change':'Draft migration'}</h3><p>{applied?'This environment matches the desired sample schema.':'Add the nullable reorder_point column, with a matching Down section.'}</p></div><span className="pill neutral">{engine}</span></div>
      {!applied && <><pre className="sql-code"><code>{migrationScript(engine)}</code></pre><p className="panel-note">Illustrative migration only. Real deployments require engine-specific validation and review.</p></>}
      <a className="button primary" href="#rollout">View reviewed rollout →</a>
    </div>
  </>
}

function RolloutPanel({ engine, state, transition }: { engine:Engine; state:RolloutState; transition:(action:RolloutAction)=>void }) {
  const actions: { action:RolloutAction; label:string; enabled:boolean }[] = [
    { action:'check', label:'Run simulated check', enabled:state.phase==='draft' },
    { action:'request', label:'Request approval', enabled:state.phase==='checked' },
    { action:'approve', label:'Simulate reviewer approval', enabled:state.phase==='requested' },
    { action:'advance', label:state.applied.length<3?'Simulate '+environments[state.applied.length]:'Rollout complete', enabled:state.phase==='approved' },
  ]
  const phaseLabel = { draft:'Draft', checked:'Checked', requested:'Awaiting approval', approved:'Approved', completed:'Completed' }
  return <>
    <div className="panel-title"><div><h2>Review a staged rollout</h2><p>Explore the review gates before simulated changes progress through the fleet.</p></div><span className={'pill '+(state.phase==='completed'?'unchanged':'neutral')} role="status">{phaseLabel[state.phase]}</span></div>
    <div className="panel control-panel">
      <div className="result-header"><div><h3>Migration: add reorder threshold</h3><p>{engine} · inventory table</p></div><strong>{state.applied.length} / 3 applied</strong></div>
      <div className="rollout-stages">{environments.map((env, index) => <div key={env} className={state.applied.includes(env)?'stage done':'stage'}><span className="stage-number">{state.applied.includes(env)?'✓':index+1}</span><div><strong>{env}</strong><p>{state.applied.includes(env)?'Applied in simulation':'Pending'}</p></div></div>)}</div>
      <div className="rollout-actions">{actions.map(action => <button key={action.action} disabled={!action.enabled} className={'button '+(action.enabled?'primary':'secondary')} onClick={() => transition(action.action)}>{action.label}</button>)}</div>
      <p className="panel-note">All checks, reviewer actions and applications are simulated locally. No SQL is executed.</p>
    </div>
    <div className="panel migration-panel"><h3>Activity log</h3><ol className="activity" aria-live="polite">{state.events.map((event,index) => <li key={index}>{event}</li>)}</ol><a className="button secondary" href="#fleet">View fleet overview →</a></div>
  </>
}

function FleetPanel({ engine, state }: { engine:Engine; state:RolloutState }) {
  return <>
    <div className="panel-title"><div><h2>Fleet overview</h2><p>Track which synthetic environments have received the release schema.</p></div><span className="pill neutral">{engine}</span></div>
    <div className="count-grid fleet-counts"><div className="stat"><span>Environments</span><strong>3</strong></div><div className="stat unchanged"><span>In sync</span><strong>{state.applied.length}</strong></div><div className="stat changed"><span>With drift</span><strong>{3-state.applied.length}</strong></div></div>
    <div className="panel result-panel"><div className="result-header"><h3>Environment status</h3></div><div className="table-scroll" tabIndex={0} aria-label="Scrollable fleet status"><table><thead><tr><th>Environment</th><th>Engine</th><th>Schema status</th></tr></thead><tbody>{environments.map(env => <tr key={env}><td>{env}</td><td>{engine}</td><td><span className={'pill '+(state.applied.includes(env)?'unchanged':'changed')}>{state.applied.includes(env)?'In sync':'Missing reorder_point'}</span></td></tr>)}</tbody></table></div></div>
    <div className="panel panel-actions"><a className="button primary" href="#rollout">View rollout →</a><a className="button secondary" href="#schema">Inspect schema →</a></div>
  </>
}

function App() {
  const [section, setSection] = useState<Section>(currentSection)
  const [engine, setEngine] = useState<Engine>('SQL Server')
  const [state, setState] = useState(initialRollout)
  const [revision, setRevision] = useState(0)
  useEffect(() => {
    const listener = () => setSection(currentSection())
    window.addEventListener('hashchange', listener)
    return () => window.removeEventListener('hashchange', listener)
  }, [])
  const reset = () => { setState(initialRollout()); setRevision(value => value+1) }
  function changeEngine(next:Engine) { if(next!==engine) { setEngine(next); reset() } }
  return <main className="shell demo-shell" id="workspace">
    <div className="demo-intro"><div><span className="simulation"><span aria-hidden="true">●</span> Simulation · synthetic data only</span><h1>Interactive demo</h1><p>Explore database workflows without connecting to a server.</p></div><a href="https://github.com/tironiluca/sql-deploy-studio/releases" className="button secondary">Get the full app ↗</a></div>
    <div className="workspace">
      <aside className="sidebar">
        <div className="sidebar-heading">Demo workspace</div>
        <nav aria-label="Demo workflows">{sections.map(item => <a key={item.id} href={'#'+item.id} aria-current={section===item.id?'page':undefined}><span aria-hidden="true">{item.icon}</span>{item.label}</a>)}</nav>
        <div className="sidebar-options"><label>Database engine<select value={engine} onChange={event => changeEngine(event.target.value as Engine)}>{engines.map(item => <option key={item}>{item}</option>)}</select></label><p>Switching engines resets the simulation.</p><button className="button secondary" onClick={reset}>Reset demo</button></div>
        <p className="sidebar-note">No sign-in, credentials, database connection, or server execution. Progress is kept only until reset or reload.</p>
      </aside>
      <section className="workflow" aria-label={sections.find(item => item.id===section)?.label}>
        <div className="workspace-bar"><span>{engine} / Synthetic inventory</span><span className="live-dot">Local only</span></div>
        <div className="workflow-body" key={revision}>
          {section==='query' && <QueryPanel engine={engine}/>}
          {section==='schema' && <SchemaPanel engine={engine} state={state}/>}
          {section==='rollout' && <RolloutPanel engine={engine} state={state} transition={action => setState(previous => rolloutTransition(previous, action, engine))}/>}
          {section==='fleet' && <FleetPanel engine={engine} state={state}/>}
        </div>
      </section>
    </div>
    <footer className="demo-footer"><span>Guided simulation, not a hosted instance of SQL Deploy Studio.</span><a href="https://github.com/tironiluca/sql-deploy-studio/blob/main/docs/multi-engine.md">Database compatibility and limitations ↗</a></footer>
  </main>
}

createRoot(document.getElementById('root')!).render(<App/>)
