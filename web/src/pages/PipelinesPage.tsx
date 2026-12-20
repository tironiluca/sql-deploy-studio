import { useEffect, useState } from 'react'
import * as api from '../api'
import MigrationPicker from '../components/MigrationPicker'
import ProgressiveRolloutForm from '../components/ProgressiveRolloutForm'
import RolloutTemplates from '../components/RolloutTemplates'
import { useWorkspacePermission } from '../workspace'
import { engineNames, selectedEngine } from '../connections'

function statusColor(status: string) {
  switch (status) {
    case 'Succeeded': return 'var(--ok)'
    case 'Failed': return 'var(--err)'
    case 'Rejected': return 'var(--err)'
    case 'RolledBack': return 'var(--warn)'
    case 'PendingApproval': return 'var(--warn)'
    case 'Cancelled': return 'var(--muted)'
    case 'Blocked': return 'var(--muted)'
    case 'Running': return 'var(--accent)'
    default: return 'var(--muted)'
  }
}

type StageDraft = { name:string, targetIds:string[] }

export default function PipelinesPage(){
  const canDeploy=useWorkspacePermission('Deploy')
  const [error,setError]=useState(''),[busy,setBusy]=useState(false)
  const [targets,setTargets] = useState<api.Target[]>([])
  const [items,setItems] = useState<api.PipelineSummary[]>([])
  const [selectedId,setSelectedId] = useState<string|undefined>()
  const [detail,setDetail] = useState<api.PipelineDetail|undefined>()

  const [label,setLabel] = useState('')
  const [mode,setMode] = useState<'Apply'|'DryRunCompile'|'DryRunTransaction'|'Rollback'>('Apply')
  const [toVersion,setToVersion] = useState('')
  const [versions,setVersions] = useState<string[]>([])
  const [stages,setStages] = useState<StageDraft[]>([{name:'Dev', targetIds:[]}, {name:'Prod', targetIds:[]}])

  useEffect(()=>{ api.listTargets().then(setTargets).catch(e=>setError(e.message)) },[])
  async function load(){ setItems(await api.listPipelines()) }
  useEffect(()=>{ load().catch(e=>setError(e.message)); const id = setInterval(()=>load().catch(()=>{}), 4000); return ()=>clearInterval(id) },[])

  useEffect(()=>{
    if(!selectedId) return
    let cancelled = false
    async function tick(){try{ const d = await api.getPipeline(selectedId!); if(!cancelled) setDetail(d) }catch(e){if(!cancelled)setError((e as Error).message)}}
    tick()
    const id = setInterval(tick, 3000)
    return ()=>{ cancelled = true; clearInterval(id) }
  },[selectedId])

  function addStage(){ setStages(s => [...s, {name:`Stage ${s.length+1}`, targetIds:[]}]) }
  function removeStage(i:number){ setStages(s => s.filter((_,idx)=>idx!==i)) }
  function setStageName(i:number, name:string){ setStages(s => s.map((st,idx)=> idx===i? {...st, name} : st)) }
  function toggleStageTarget(i:number, targetId:string, checked:boolean){
    setStages(s => s.map((st,idx)=> idx===i? {...st, targetIds: checked? [...st.targetIds, targetId] : st.targetIds.filter(t=>t!==targetId)} : st))
  }

  async function submit(){
    setBusy(true);setError('')
    try{await api.createPipeline({ label: label||undefined, mode, versions: needsMigrations ? versions : [], toVersion: mode==='Rollback'? toVersion : undefined, stages });setLabel('');await load()}
    catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  async function control(stage:api.PipelineStage,release:boolean){if(!detail)return;setBusy(true);setError('');try{if(release)await api.apiFetch(`/api/pipelines/${detail.id}/stages/${stage.deploymentId}/release`,{method:'POST'});else await api.cancelDeployment(stage.deploymentId,'Stopped during progressive rollout review.');setDetail(await api.getPipeline(detail.id));await load()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}

  // Rollback walks the whole migration set down to toVersion; every other mode
  // runs only the scripts picked here, never the whole folder of old uploads.
  const needsMigrations = mode !== 'Rollback'
  const engine = selectedEngine(targets.filter(t => stages.some(stage => stage.targetIds.includes(t.id))))
  const engineIssue = engine === 'mixed' ? 'Choose connections for a single database engine across all stages.'
    : engine === 'mysql' && mode === 'DryRunTransaction' ? 'MySQL cannot use transaction simulation. Choose a compile check or a disposable database.' : ''
  const canSubmit = !engineIssue && stages.length > 0 && stages.every(s => s.name.trim() && s.targetIds.length > 0) && (!needsMigrations || versions.length > 0)

  return (
    <div className="card pipelines-page">
      <h2>Staged Rollout (Pipelines)</h2>
      {error && <p role="alert">{error}</p>}
      <p style={{color:'var(--muted)'}}>Run the same script through an ordered set of stages (e.g. Dev → QA → Prod) — each stage only unblocks once the previous one succeeds.</p>

      {canDeploy && <ProgressiveRolloutForm targets={targets} onCreated={id=>{setSelectedId(id);void load().catch(e=>setError(e.message))}}/>}
      {canDeploy && <RolloutTemplates setup={{label,mode,versions,toVersion,stages}} valid={canSubmit} onLoad={s=>{setLabel(s.label);setMode(s.mode);setVersions(s.versions);setToVersion(s.toVersion);setStages(s.stages)}} onCreated={id=>{setSelectedId(id);void load().catch(e=>setError(e.message))}}/>}
      <div className="pipeline-workspace">
      <section className="pipeline-setup" aria-label="Pipeline setup">
      <div style={{display:'grid', gridTemplateColumns:'minmax(0, 1fr) minmax(0, 1fr)', gap:8, marginBottom:8}}>
        <input className="input" placeholder="Label (optional)" value={label} onChange={e=>setLabel(e.target.value)} />
        <select className="select" value={mode} onChange={e=>setMode(e.target.value as any)}>
          <option>Apply</option>
          <option>DryRunCompile</option>
          <option disabled={engine === 'mysql'}>DryRunTransaction</option>
          <option>Rollback</option>
        </select>
      </div>
      {engineIssue && <p role="alert">{engineIssue}</p>}
      {mode==='Rollback' && <input className="input" placeholder='toVersion' value={toVersion} onChange={e=>setToVersion(e.target.value)} style={{marginBottom:8}} />}
      {needsMigrations && <div style={{marginBottom:8}}><MigrationPicker selected={versions} onChange={setVersions} /></div>}

      <div className="pipeline-stages">
      {stages.map((stage, i) => (
        <div key={i} className="card" style={{marginBottom:8, background:'var(--card-alt)'}}>
          <div style={{display:'flex', gap:8, alignItems:'center', marginBottom:8}}>
            <input className="input" placeholder='Stage name' value={stage.name} onChange={e=>setStageName(i, e.target.value)} />
            <button className="btn" onClick={()=>removeStage(i)} disabled={stages.length<=1}>Remove</button>
          </div>
          <div className="pipeline-connections">
            {targets.map(t => (
              <label key={t.id} style={{display:'block', padding:'4px 8px'}}>
                <input type='checkbox' checked={stage.targetIds.includes(t.id)} onChange={e=>toggleStageTarget(i, t.id, e.target.checked)} />
                <span style={{marginLeft:8}}>{t.name} {t.engine && t.engine !== 'sqlserver' && <span className="badge">{engineNames[t.engine]}</span>} {(t.tags||[]).length? `(${t.tags.join(',')})`: ''}</span>
              </label>
            ))}
          </div>
        </div>
      ))}
      </div>
      <div style={{display:'flex', gap:8, marginBottom:16}}>
        <button className="btn" onClick={addStage}>Add stage</button>
        <button className="btn" onClick={submit} disabled={busy || !canDeploy || !canSubmit}>Create pipeline</button>
      </div>
      </section>

      <section className="pipeline-history" aria-label="Pipeline history">
        <div className="pipeline-table-wrap">
        <table className="table">
          <thead><tr><th>Created</th><th>Label</th><th>Mode</th><th>Status</th><th>Stages</th></tr></thead>
          <tbody>
            {items.map(p => (
              <tr key={p.id} onClick={()=>setSelectedId(p.id)} style={{cursor:'pointer', background: p.id===selectedId? 'var(--row-selected)':undefined}}>
                <td>{new Date(p.createdAt).toLocaleString()}</td>
                <td>{p.label || '—'}</td>
                <td>{p.mode}</td>
                <td><span className="badge" style={{color: statusColor(p.overallStatus), borderColor: statusColor(p.overallStatus)}}>{p.overallStatus}</span></td>
                <td>{p.stageCount}</td>
              </tr>
            ))}
            {!items.length && <tr><td colSpan={5}>No pipelines yet.</td></tr>}
          </tbody>
        </table>
        </div>

        <div className="pipeline-detail">
          {!detail && <p style={{color:'var(--muted)'}}>Select a pipeline to see its stages.</p>}
          {detail && (
            <>
              <h3 style={{marginTop:0}}>{detail.label || detail.mode}</h3>
              <table className="table">
                <thead><tr><th>#</th><th>Stage</th><th>Status</th><th>Connections</th></tr></thead>
                <tbody>
                  {detail.stages.map(s => (
                    <tr key={s.deploymentId}>
                      <td>{s.stageIndex + 1}</td>
                      <td>{s.stageName}</td>
                      <td style={{color: statusColor(s.status)}}>{s.status}{s.observationUntilUtc && <p className="hint">Observation until {new Date(s.observationUntilUtc).toLocaleString()}</p>}
                        {canDeploy && s.status==='AwaitingRelease' && <button className="btn nav-button" disabled={busy} onClick={()=>void control(s,true)}>Release cohort</button>}
                        {canDeploy && ['Observing','AwaitingRelease'].includes(s.status) && <button className="btn btn-danger" disabled={busy} onClick={()=>void control(s,false)}>Cancel remaining rollout</button>}
                      </td>
                      <td>{s.targetCount}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </>
          )}
        </div>
      </section>
      </div>
    </div>
  )
}
