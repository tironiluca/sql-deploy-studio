import {ReactNode,useState} from 'react'
import {CREDENTIAL_HORIZON_DAYS,DashboardConnection,DashboardCredential,DashboardDrift,DashboardMaintenance,DashboardRun,Slice,Tile,Tone,captureState,chronological,credentialMeter,driftSlices,healthState,maintenanceTimeline,percent,rateTone,runOutcome} from '../dashboardStats'
import type {DashboardCapture} from '../dashboardStats'

// Presentational charts for the Dashboard. Colours come from the theme tokens through
// the `dash-tone-*` classes (see styles/dashboard.css); each state also has a symbol and
// a text label, so nothing relies on colour alone.

const when=(value:string)=>new Date(value).toLocaleString()
const day=(value:number)=>new Date(value).toLocaleDateString()

export function Panel({title,tone,wide,children}:{title:string,tone?:Tone,wide?:boolean,children:ReactNode}){
  return <section className={`dash-panel${wide?' dash-wide':''}${tone?` dash-attn dash-tone-${tone}`:''}`}><h4>{title}</h4>{children}</section>
}

export function Records({summary,children}:{summary:string,children:ReactNode}){
  return <details className="dash-records"><summary>{summary}</summary>{children}</details>
}

export function StatTiles({tiles}:{tiles:Tile[]}){
  return <ul className="dash-tiles" aria-label="Attention summary">{tiles.map(t=><li key={t.key} className={`dash-tile dash-tone-${t.tone}`}>
    <span className="dash-tile-label">{t.label}</span><span className="dash-tile-value">{t.value}</span><span className="dash-tile-status">{t.status}</span><span className="dash-tile-icon" aria-hidden="true">{t.symbol}</span>
  </li>)}</ul>
}

export function StateChip({state,children}:{state:{symbol:string,tone:Tone,label:string},children:ReactNode}){
  return <span className={`dash-chip dash-tone-${state.tone}`} title={state.label}><span className="dash-chip-symbol" aria-hidden="true">{state.symbol}</span>{children}</span>
}

// Ring gauge: the single ratio the run history says most about. Track is a light step of the same tone.
export function RingGauge({rate,finished}:{rate:number|null,finished:number}){
  const r=42,circumference=2*Math.PI*r,filled=(rate??0)*circumference,tone=rateTone(rate)
  return <figure className={`dash-ring dash-tone-${tone}`}>
    <svg viewBox="0 0 100 100" role="img" aria-label={rate===null?'Run success rate: no finished runs':`Run success rate: ${percent(rate)} of ${finished} finished runs`}>
      <circle className="dash-ring-track" cx="50" cy="50" r={r}/>
      {rate!==null&&<circle className="dash-ring-fill" cx="50" cy="50" r={r} transform="rotate(-90 50 50)" strokeDasharray={`${filled} ${circumference}`}/>}
      <text className="dash-ring-value" x="50" y="50" textAnchor="middle" dominantBaseline="central">{percent(rate)}</text>
    </svg>
    <figcaption>Run success rate<small>{rate===null?'No finished runs':`${finished} finished runs`}</small></figcaption>
  </figure>
}

// Part-to-whole bar: segments are separated by a surface-coloured gap, never an outline.
export function StackedBar({slices,label}:{slices:Slice[],label:string}){
  const summary=slices.length?slices.map(s=>`${s.count} ${s.label}`).join(', '):'no data'
  return <div className={`dash-stack${slices.length?'':' empty'}`} role="img" aria-label={`${label}: ${summary}`}>
    {slices.map(s=><span key={s.key} className={`dash-seg dash-tone-${s.tone}`} style={{flexGrow:s.count}} title={`${s.label}: ${s.count}`}/>)}
  </div>
}

export function Legend({slices}:{slices:Slice[]}){
  return <ul className="dash-legend">{slices.map(s=><li key={s.key}><span className={`dash-swatch dash-tone-${s.tone}`} aria-hidden="true">{s.symbol}</span>{s.label} <strong>{s.count}</strong></li>)}</ul>
}

// One cell per run, oldest to newest. Hovering or focusing a cell reads its details out below,
// which also works from the keyboard and cannot be clipped by the card edge like a tooltip.
export function RunStrip({runs}:{runs:DashboardRun[]}){
  const ordered=chronological(runs),[activeId,setActiveId]=useState<string>()
  const describe=(run:DashboardRun)=>`${run.status} · ${run.mode} · ${run.requestedBy} · ${when(run.createdAtUtc)}`
  const shown=ordered.find(run=>run.id===activeId)
  const readout=shown?describe(shown):ordered.length?`Latest: ${describe(ordered[ordered.length-1])}`:''
  return <div className="dash-strip-wrap">
    <ol className="dash-strip" aria-label="Recent runs, oldest to newest">{ordered.map(run=>{const outcome=runOutcome(run.status);return <li key={run.id}>
      <span role="img" tabIndex={0} aria-label={describe(run)} className={`dash-cell dash-tone-${outcome.tone}${run.id===activeId?' active':''}`} onMouseEnter={()=>setActiveId(run.id)} onFocus={()=>setActiveId(run.id)} onMouseLeave={()=>setActiveId(undefined)} onBlur={()=>setActiveId(undefined)}>{outcome.symbol}</span>
    </li>})}</ol>
    <div className="dash-strip-ends" aria-hidden="true"><span>Oldest</span><span>Newest</span></div>
    <p className="dash-readout">{readout}</p>
  </div>
}

export function HealthMatrix({connections}:{connections:DashboardConnection[]}){
  return <ul className="dash-health">{connections.map(c=><li key={c.id}>
    <strong className="dash-health-name">{c.name}</strong>
    {c.profiles.length?<ul className="dash-chips">{c.profiles.map(p=><li key={p.id}><StateChip state={healthState(p.status)}>{p.name}: {p.status}{p.checkedAtUtc?` · ${when(p.checkedAtUtc)}`:''}</StateChip></li>)}</ul>:<span className="hint">No credential profiles</span>}
  </li>)}</ul>
}

// Meter per credential: the fill is the share of the 30-day lookahead still remaining.
export function ExpiryMeters({credentials,now}:{credentials:DashboardCredential[],now:number}){
  return <ul className="dash-meters">{credentials.map(c=>{const m=credentialMeter(c,now);return <li key={c.id} className={`dash-meter-row dash-tone-${m.tone}`}>
    <span className="dash-meter-name">{c.name}</span>
    <span className="dash-meter-track" role="img" aria-label={`${c.name}: ${m.label}${m.daysLeft?` of a ${CREDENTIAL_HORIZON_DAYS}-day lookahead`:''}`}><span className="dash-meter-fill" style={{width:`${m.fraction*100}%`}}/></span>
    <span className="dash-meter-label"><span className="dash-chip-symbol" aria-hidden="true">{m.symbol}</span>{m.label}{c.expiresAtUtc&&!c.disabled?` · ${day(Date.parse(c.expiresAtUtc))}`:''}</span>
  </li>})}</ul>
}

export function DriftBar({signal}:{signal:DashboardDrift}){
  return <li className="dash-drift-row"><StackedBar slices={driftSlices(signal)} label="Out-of-band drift"/><span>{signal.addedCount} added · {signal.changedCount} changed · {signal.removedCount} removed · {when(signal.detectedAtUtc)}</span></li>
}

// Every environment's windows and freezes on one shared axis from now to the last end.
export function MaintenanceTimeline({maintenance,now}:{maintenance:DashboardMaintenance[],now:number}){
  const timeline=maintenanceTimeline(maintenance,now)
  if(!timeline)return <p className="hint">No upcoming windows or freezes.</p>
  return <div className="dash-timeline">
    <div className="dash-timeline-row dash-axis" aria-hidden="true"><span/><span className="dash-axis-ends"><span>Now</span><span>{day(timeline.end)}</span></span></div>
    {timeline.rows.map(row=><div key={row.environment} className="dash-timeline-row">
      <strong className="dash-timeline-name">{row.environment||'Unassigned environment'}</strong>
      <div className="dash-track" role="img" aria-label={`${row.environment||'Unassigned environment'}: ${row.windows.length} upcoming windows, ${row.freezes.length} freezes`}>
        {row.windows.map((s,i)=><span key={`w${i}`} className="dash-bar window" style={{left:`${s.left}%`,width:`${Math.min(s.width,100-s.left)}%`}}/>)}
        {row.freezes.map((s,i)=><span key={`f${i}`} className="dash-bar freeze" style={{left:`${s.left}%`,width:`${Math.min(s.width,100-s.left)}%`}}/>)}
      </div>
    </div>)}
    <ul className="dash-legend"><li><span className="dash-swatch dash-bar-key window" aria-hidden="true"/>Maintenance window</li><li><span className="dash-swatch dash-bar-key freeze" aria-hidden="true"/>Freeze</li></ul>
  </div>
}

export function CaptureRows({captures}:{captures:DashboardCapture[]}){
  return <ul className="dash-rows">{captures.map(t=><li key={t.id}><StateChip state={captureState(t)}>{t.alias || t.targetId}: {t.lastStatus ?? 'Never captured'}{t.stale?' · stale':''}{!t.enabled?' · paused':''}</StateChip></li>)}</ul>
}
