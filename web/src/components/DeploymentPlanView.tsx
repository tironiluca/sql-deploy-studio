import { useState } from 'react'
import { apiFetch } from '../api'

export type PlanDocument={rollout?:{pipelineId:string,stageIndex:number,cohorts:string[][],settings:{batchSize:number,observationSeconds:number,stopAfterFailures:number,pauseBetweenBatches:boolean}},policies?:{environment:string,revision:string,rules:{actionGrants?:{userId?:string,groupSid?:string,permissions:string}[]|null,requiredAssertions?:string[],approvalsRequired:number,approvalExpiryMinutes:number,approverGroups?:string[],independentApprover:boolean,requirePrechecks:boolean,requirePostchecks:boolean,maximumRisk:string,maintenanceWindows?:{startUtc:string,endUtc:string}[],freezes?:{startUtc:string,endUtc:string}[]},exception?:{id:string,reason:string,waive:string[],expiresAtUtc:string}}[],assertions?:{id:string,phase:string,kind:string,type:string,operator:string,expected?:string,timeoutSeconds:number,sql:string}[],releaseId:string,releaseSha256:string,policyVersion:string,parameters:{name:string,type:string,value:unknown}[],identifiers:Record<string,string>,profiles:{targetId:string,profileId:string,revision:string,context?:{profileName?:string}}[],targets:{targetId:string,identity:{server:string,database:string},history:{version:string,hash:string}[],historySha256:string,preflight?:{code:string,passed:boolean,summary:string,required:boolean}[],schemaPreconditions?:{key:string,exists:boolean,sha256?:string}[],steps:{version:string,direction:string,sqlSha256:string}[]}[]}

export function PlanSummary({plan}:{plan:PlanDocument}) {
  return <div className="deployment-plan-summary"><p className="hint">Policy {plan.policyVersion}. Each connection must still match its expected database identity and migration history when execution acquires the database lock.</p>
    {plan.rollout && <details><summary>Reviewed progressive rollout</summary><p>Cohort {plan.rollout.stageIndex+1} of {plan.rollout.cohorts.length} · Batch limit {plan.rollout.settings.batchSize} · Observation {plan.rollout.settings.observationSeconds}s · Stop after {plan.rollout.settings.stopAfterFailures} target failure(s) · Manual release {plan.rollout.settings.pauseBetweenBatches?'Required':'Optional'}</p><ol>{plan.rollout.cohorts.map((ids,index)=><li key={index}>{index===0?'Canary':`Batch ${index}`}: {ids.join(', ')}</li>)}</ol><p className="hint">Any failed SQL validation stops promotion. Already-active SQL can finish; each later cohort requires its environment approvals.</p></details>}
    {!!plan.policies?.length && <details><summary>Reviewed environment policies</summary>{plan.policies.map(policy=><div key={policy.environment}><p>{policy.environment || 'Unassigned'} · {policy.rules.approvalsRequired} approver(s) · Expires after {policy.rules.approvalExpiryMinutes} minutes · Risk {policy.rules.maximumRisk}</p><p>Windows groups: {policy.rules.approverGroups?.join(', ') || 'Workspace approvers'} · Independent: {policy.rules.independentApprover?'Required':'Project rules'} · Prechecks: {policy.rules.requirePrechecks?'Required':'Optional'} · Postchecks: {policy.rules.requirePostchecks?'Required':'Optional'}</p>
      {policy.rules.actionGrants!=null && <p style={{overflowWrap:'anywhere'}}>Environment grants: {policy.rules.actionGrants.map(grant=>`${grant.userId ?? grant.groupSid}: ${grant.permissions}`).join('; ') || 'All actions restricted'}</p>}
      {!!policy.rules.requiredAssertions?.length && <p>Required assertion IDs: {policy.rules.requiredAssertions.join(', ')}</p>}
      {!!policy.rules.maintenanceWindows?.length && <p>Maintenance: {policy.rules.maintenanceWindows.map(window=>`${window.startUtc} – ${window.endUtc}`).join('; ')}</p>}
      {!!policy.rules.freezes?.length && <p>Freezes: {policy.rules.freezes.map(window=>`${window.startUtc} – ${window.endUtc}`).join('; ')}</p>}
      {policy.exception && <p>Exception {policy.exception.id}: {policy.exception.reason} · Waives {policy.exception.waive.join(', ')} until {policy.exception.expiresAtUtc}</p>}</div>)}</details>}
    {plan.targets.map(target=><details key={target.targetId}><summary>{target.identity.server} / {target.identity.database} · {target.steps.length} steps · {plan.profiles.find(profile=>profile.targetId===target.targetId)?.context?.profileName ?? 'Selected credential'}</summary>
      <p className="hint" style={{overflowWrap:'anywhere'}}>Expected history SHA-256: {target.historySha256}</p>
      {target.preflight && <ul>{target.preflight.map(check=><li key={check.code}>{check.passed?'Passed':check.required?'Failed':'Advisory'} · {check.code}: {check.summary}</li>)}</ul>}
      {!!target.schemaPreconditions?.length && <p className="hint">Scoped schema preconditions: {target.schemaPreconditions.map(item=>item.key).join(', ')}</p>}
      <p>Applied: {target.history.map(entry=>entry.version).join(', ') || 'None'}</p>
      <ol>{target.steps.map(step=><li key={step.direction+step.version}>{step.direction} {step.version} · <code style={{overflowWrap:'anywhere'}}>{step.sqlSha256}</code></li>)}</ol>
      {!target.steps.length && <p>No pending steps on this connection.</p>}
    </details>)}
    {!!plan.assertions?.length && <details><summary>Reviewed validation checks</summary><ul>{plan.assertions.map(check=><li key={check.id}>{check.phase} · {check.id} · {check.kind==='ZeroRows'?'No rows expected':`${check.type} ${check.operator} ${check.expected ?? 'NULL'}`} · Timeout {check.timeoutSeconds}s<pre style={{whiteSpace:'pre-wrap'}}>{check.sql}</pre></li>)}</ul></details>}
    {!!plan.parameters.length && <details><summary>Reviewed parameter values</summary><ul>{plan.parameters.map(parameter=><li key={parameter.name}>{parameter.name} ({parameter.type}): <code>{JSON.stringify(parameter.value)}</code></li>)}</ul></details>}
    {Object.keys(plan.identifiers).length>0 && <details><summary>Reviewed identifiers</summary><ul>{Object.entries(plan.identifiers).map(([name,value])=><li key={name}>{name}: {value}</li>)}</ul></details>}
  </div>
}

export default function DeploymentPlanView({deploymentId}:{deploymentId:string}) {
  const [plan,setPlan]=useState<{id:string,sha256:string,contentJson:string,document:PlanDocument}>()
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  async function load(){setBusy(true);setError('');try{setPlan(await apiFetch(`/api/deployments/${deploymentId}/plan`))}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  function download(){if(!plan)return;const url=URL.createObjectURL(new Blob([plan.contentJson],{type:'application/json'}));const link=document.createElement('a');link.href=url;link.download=`plan-${plan.id}.json`;link.click();setTimeout(()=>URL.revokeObjectURL(url),1000)}
  return <section aria-label="Reviewed deployment plan"><button className="btn nav-button" disabled={busy} onClick={()=>void load()}>View deployment plan</button>
    {error && <p role="alert">{error}</p>}{plan && <><p style={{overflowWrap:'anywhere'}}>Plan {plan.id} · SHA-256 {plan.sha256}</p><PlanSummary plan={plan.document}/><button className="btn nav-button" onClick={download}>Export deployment plan</button></>}
  </section>
}
