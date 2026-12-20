import {useEffect,useState} from 'react'
import * as api from '../../api'

type Report={id:string,targetId:string,createdAtUtc:string,sha256:string,document:{graph:{nodes:{key:string,type:string,name:string,schema:string,unresolved:boolean,external:boolean,approximateRows?:number,allocatedBytes?:number}[],edges:{from:string,to:string,kind:string}[],missingRoots:string[],truncated:boolean},sizeStatus:string,blockingStatus:string,blocking:{sessionId:number,blockingSessionId:number,waitType:string,waitMilliseconds:number}[],durations:{deploymentId:string,version:string,state:string,durationMilliseconds?:number}[],durationsTruncated:boolean,coverage:string}}

export default function Impact(){
  const [targets,setTargets]=useState<api.Target[]>([]),[target,setTarget]=useState(''),[roots,setRoots]=useState(''),[depth,setDepth]=useState(2),[direction,setDirection]=useState('Both'),[blocking,setBlocking]=useState(false),[busy,setBusy]=useState(false),[error,setError]=useState(''),[report,setReport]=useState<Report>(),[history,setHistory]=useState<{id:string,createdAtUtc:string}[]>([])
  useEffect(()=>{api.listTargets().then(setTargets).catch(e=>setError(e.message))},[])
  async function loadHistory(id:string){const result=await api.apiFetch(`/api/impact?targetId=${encodeURIComponent(id)}`);setHistory(result.items ?? [])}
  async function choose(id:string){setTarget(id);setReport(undefined);setHistory([]);setError('');if(id)try{await loadHistory(id)}catch(e){setError((e as Error).message)}}
  async function capture(){setBusy(true);setError('');try{setReport(await api.apiFetch('/api/impact',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({targetId:target,rootKeys:roots.split('\n').map(s=>s.trim()).filter(Boolean),depth,direction,includeBlocking:blocking})}));await loadHistory(target)}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  async function open(id:string){if(!id)return;setBusy(true);setError('');try{setReport(await api.apiFetch(`/api/impact/${id}`))}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  const selected=targets.find(t=>t.id===target)
  const schema=selected?.engine==='postgresql'?'public':selected?.engine==='mysql'?selected.connectionContext?.database || 'database':'dbo'
  return <section aria-label="Dependencies and impact"><h3>Dependencies and impact</h3><p className="hint">Capture catalog references around named objects using the selected connection profile. Reports are private to your account and workspace. Static references have incomplete coverage; these observations do not authorize a deployment.</p>
    <label>Impact connection<select className="select" value={target} onChange={e=>choose(e.target.value)} disabled={busy}><option value="">Choose…</option>{targets.map(t=><option key={t.id} value={t.id}>{t.name}</option>)}</select></label>
    <label>Root object keys (one Type|Schema|Name per line)<textarea className="input" rows={3} value={roots} placeholder={`Table|${schema}|Orders\nView|${schema}|OrderSummary`} onChange={e=>setRoots(e.target.value)}/></label>
    <label>Reference direction<select className="select" value={direction} onChange={e=>setDirection(e.target.value)}><option value="Both">Both directions</option><option value="UsedBy">Used by (potentially affected)</option><option value="DependsOn">Depends on</option></select></label>
    <label>Reference depth<select className="select" value={depth} onChange={e=>setDepth(Number(e.target.value))}>{[0,1,2,3].map(d=><option key={d}>{d}</option>)}</select></label>
    <label><input type="checkbox" checked={blocking} onChange={e=>setBlocking(e.target.checked)}/>Include current database blocking sample (requires database monitoring permissions)</label>
    <button className="btn" disabled={busy||!target||!roots.trim()} onClick={capture}>{busy?'Loading impact…':'Capture impact report'}</button>
    <label>Saved private impact report<select className="select" disabled={busy} value={report?.id ?? ''} onChange={e=>open(e.target.value)}><option value="">Choose…</option>{history.map(r=><option key={r.id} value={r.id}>{new Date(r.createdAtUtc).toLocaleString()} · {r.id}</option>)}</select></label>
    {error&&<p role="alert">{error}</p>}{report&&<><p role="status" style={{overflowWrap:'anywhere'}}>Captured {new Date(report.createdAtUtc).toLocaleString()} · SHA-256 {report.sha256}</p><p className="hint">{report.document.coverage}</p>
      {report.document.graph.truncated&&<p>Graph truncated; narrow the roots or depth.</p>}{!!report.document.graph.missingRoots.length&&<p>Missing or unavailable roots: {report.document.graph.missingRoots.join(', ')}</p>}
      <h4>Objects and size hints · {report.document.sizeStatus}</h4><div className="table-scroll"><table className="table"><thead><tr><th>Object</th><th>Coverage</th><th>Approximate rows</th><th>Allocated bytes</th></tr></thead><tbody>{report.document.graph.nodes.map(n=><tr key={n.key}><td>{n.key}</td><td>{n.external?'External':n.unresolved?'Unresolved':'Catalog'}</td><td>{n.approximateRows?.toLocaleString() ?? 'Unknown'}</td><td>{n.allocatedBytes?.toLocaleString() ?? 'Unknown'}</td></tr>)}</tbody></table></div>
      <h4>References (from depends on to)</h4><ul>{report.document.graph.edges.map((e,i)=><li key={i}>{e.from} → {e.to} · {e.kind}</li>)}</ul>
      <h4>Recorded blocking · {report.document.blockingStatus}</h4>{report.document.blockingStatus==='Sampled'&&!report.document.blocking.length&&<p>No blocking observed in this sample.</p>}<ul>{report.document.blocking.map((b,i)=><li key={i}>Session {b.sessionId} blocked by {b.blockingSessionId} · {b.waitType} · {b.waitMilliseconds} ms</li>)}</ul>
      <h4>Recorded target migration durations</h4><p className="hint">These timings belong to migration steps on this physical database. They are not object-specific measurements.</p><ul>{report.document.durations.map((d,i)=><li key={i}>Run {d.deploymentId} · {d.version} · {d.state} · {d.durationMilliseconds==null?'In progress / unknown':`${d.durationMilliseconds.toLocaleString()} ms`}</li>)}</ul>{report.document.durationsTruncated&&<p>Duration history is bounded to 100 steps.</p>}
    </>}
  </section>
}
