import { useEffect, useState } from 'react'
import { apiFetch } from '../api'
import EnvironmentGrantEditor,{type ActionGrant} from './EnvironmentGrantEditor'

type Interval={startUtc:string,endUtc:string}
type Exception={id:string,releaseId:string,expiresAtUtc:string,reason:string,waive:string[]}
type Rules={actionGrants:ActionGrant[]|null,requiredAssertions:string[],approvalsRequired:number,approvalExpiryMinutes:number,approverGroups:string[],independentApprover:boolean,requirePrechecks:boolean,requirePostchecks:boolean,maximumRisk:string,maintenanceWindows:Interval[],freezes:Interval[],exceptions:Exception[]}
type Policy={environment:string,revision:string,rules:Rules}
const defaults=():Rules=>({actionGrants:null,requiredAssertions:[],approvalsRequired:1,approvalExpiryMinutes:1440,approverGroups:[],independentApprover:false,requirePrechecks:false,requirePostchecks:false,maximumRisk:'Any',maintenanceWindows:[],freezes:[],exceptions:[]})

function Intervals({label,value,onChange}:{label:string,value:Interval[],onChange:(value:Interval[])=>void}) {
  const [start,setStart]=useState(''),[end,setEnd]=useState('')
  return <fieldset><legend>{label}</legend><p className="hint">Times are UTC. An empty maintenance list permits any time.</p>
    <label>Start UTC<input className="input" type="datetime-local" value={start} onChange={e=>setStart(e.target.value)}/></label>
    <label>End UTC<input className="input" type="datetime-local" value={end} onChange={e=>setEnd(e.target.value)}/></label>
    <button type="button" className="btn nav-button" disabled={!start || !end || start>=end} onClick={()=>{onChange([...value,{startUtc:new Date(start+'Z').toISOString(),endUtc:new Date(end+'Z').toISOString()}]);setStart('');setEnd('')}}>Add {label.toLowerCase()} interval</button>
    <ul>{value.map((interval,index)=><li key={index}>{interval.startUtc} – {interval.endUtc} <button type="button" className="btn nav-button" onClick={()=>onChange(value.filter((_,i)=>i!==index))}>Remove interval</button></li>)}</ul>
  </fieldset>
}

export default function EnvironmentPolicySettings({allowGroups}:{allowGroups:boolean}) {
  const [policies,setPolicies]=useState<Policy[]>([]),[environment,setEnvironment]=useState(''),[revision,setRevision]=useState<string>()
  const [rules,setRules]=useState<Rules>(defaults),[error,setError]=useState(''),[notice,setNotice]=useState(''),[busy,setBusy]=useState(false)
  const [exception,setException]=useState<Exception>({id:'',releaseId:'',expiresAtUtc:'',reason:'',waive:[]})
  async function load(){setPolicies(await apiFetch('/api/environment-policies'))}
  useEffect(()=>{load().catch(e=>setError(e.message))},[])
  function edit(policy?:Policy){setEnvironment(policy?.environment ?? '');setRevision(policy?.revision);setRules({...defaults(),...policy?.rules,requiredAssertions:policy?.rules.requiredAssertions ?? [],approverGroups:policy?.rules.approverGroups ?? [],maintenanceWindows:policy?.rules.maintenanceWindows ?? [],freezes:policy?.rules.freezes ?? [],exceptions:policy?.rules.exceptions ?? []});setNotice('');setError('')}
  async function save(event:React.FormEvent){event.preventDefault();setBusy(true);setNotice('');setError('');try{const saved=await apiFetch('/api/environment-policies',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({environment,revision,rules:{...rules,requiredAssertions:rules.requiredAssertions.map(id=>id.trim()).filter(Boolean),approverGroups:rules.approverGroups.map(group=>group.trim()).filter(Boolean)}})});setRevision(saved.revision);setNotice('Policy saved. Existing plans must be reviewed again if the policy changed.');await load()}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  return <section aria-label="Environment policies"><h4>Environment policies</h4><p className="hint">Rules apply to every project connection with the same environment name. Blank names cover unassigned connections. Changes require new plans and approvals.</p>
    {error && <p role="alert">{error}</p>}{notice && <p role="status">{notice}</p>}
    <div className="connection-actions"><button className="btn nav-button" onClick={()=>edit()}>New environment policy</button>{policies.map(policy=><button className="btn nav-button" key={policy.environment} onClick={()=>edit(policy)}>Edit {policy.environment || 'Unassigned'} policy</button>)}</div>
    <form onSubmit={save}><div className="connection-actions">
      <label>Environment name<input className="input" maxLength={100} value={environment} disabled={!!revision} onChange={e=>setEnvironment(e.target.value)}/></label>
      <label>Required approvers<input className="input" type="number" min={1} max={5} value={rules.approvalsRequired} onChange={e=>setRules({...rules,approvalsRequired:Number(e.target.value)})}/></label>
      <label>Approval expiry (minutes)<input className="input" type="number" min={1} max={10080} value={rules.approvalExpiryMinutes} onChange={e=>setRules({...rules,approvalExpiryMinutes:Number(e.target.value)})}/></label>
      <label>Maximum SQL risk<select className="select" value={rules.maximumRisk} onChange={e=>setRules({...rules,maximumRisk:e.target.value})}><option value="Any">Review all findings</option><option value="NoHigh">Block High findings</option><option value="NoWarnings">Block High and Warning findings</option></select></label>
    </div>
      {(allowGroups || rules.approverGroups.length > 0) && <label>Windows approver groups (one per line)<textarea className="input" value={rules.approverGroups.join('\n')} onChange={e=>setRules({...rules,approverGroups:e.target.value.split('\n')})}/></label>}
      <label>Required assertion IDs (one per line)<textarea className="input" value={rules.requiredAssertions.join('\n')} onChange={e=>setRules({...rules,requiredAssertions:e.target.value.split('\n')})}/></label>
      {allowGroups && <p className="hint">Leave empty for project approvers. Group rules use the signed-in Windows identity and also require project approval permission.</p>}
      {(['independentApprover','requirePrechecks','requirePostchecks'] as const).map((key,index)=><label className="schema-toggle" key={key}><input type="checkbox" checked={rules[key]} onChange={e=>setRules({...rules,[key]:e.target.checked})}/>{['Require an approver other than the requester','Require pre-deployment SQL checks','Require post-deployment SQL checks'][index]}</label>)}
      <EnvironmentGrantEditor allowGroups={allowGroups} grants={rules.actionGrants} onChange={actionGrants=>setRules({...rules,actionGrants})}/>
      <Intervals label="Maintenance windows" value={rules.maintenanceWindows} onChange={value=>setRules({...rules,maintenanceWindows:value})}/>
      <Intervals label="Freezes" value={rules.freezes} onChange={value=>setRules({...rules,freezes:value})}/>
      <fieldset><legend>Release exceptions</legend><p className="hint">Exceptions are frozen into a plan for one release and environment. Approvers review their reason and expiry; required approvals and SQL checks always apply.</p>
        <label>Exception ID<input className="input" maxLength={100} value={exception.id} onChange={e=>setException({...exception,id:e.target.value})}/></label>
        <label>Release ID<input className="input" value={exception.releaseId} onChange={e=>setException({...exception,releaseId:e.target.value})}/></label>
        <label>Exception expiry UTC<input className="input" type="datetime-local" value={exception.expiresAtUtc} onChange={e=>setException({...exception,expiresAtUtc:e.target.value})}/></label>
        <label>Exception reason<input className="input" maxLength={2000} value={exception.reason} onChange={e=>setException({...exception,reason:e.target.value})}/></label>
        {['Window','Freeze','Risk'].map(rule=><label className="schema-toggle" key={rule}><input type="checkbox" checked={exception.waive.includes(rule)} onChange={e=>setException({...exception,waive:e.target.checked?[...exception.waive,rule]:exception.waive.filter(item=>item!==rule)})}/>Waive {rule.toLowerCase()}</label>)}
        <button className="btn nav-button" type="button" disabled={!exception.id || !exception.releaseId || !exception.reason || !exception.expiresAtUtc || !exception.waive.length} onClick={()=>{setRules({...rules,exceptions:[...rules.exceptions,{...exception,expiresAtUtc:new Date(exception.expiresAtUtc+'Z').toISOString()}]});setException({id:'',releaseId:'',reason:'',expiresAtUtc:'',waive:[]})}}>Add release exception</button>
        <ul>{rules.exceptions.map((item,index)=><li key={index}>{item.id}: {item.reason} · {item.releaseId} · {item.waive.join(', ')} · {item.expiresAtUtc} <button type="button" className="btn nav-button" onClick={()=>setRules({...rules,exceptions:rules.exceptions.filter((_,i)=>i!==index)})}>Remove exception</button></li>)}</ul>
      </fieldset><button className="btn" disabled={busy}>Save environment policy</button>
    </form>
  </section>
}
