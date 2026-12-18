import {useEffect,useRef,useState} from 'react'
import {apiFetch,workspaceFetch,getCurrentUser} from '../api'
import {useWorkspacePermission} from '../workspace'

type Entry={id:number,authorName:string,kind:string,body:string,decision?:string,ticketUrl?:string,createdAtUtc:string,releaseSha256?:string,planSha256?:string}
type Record={items:Entry[],releaseSha256?:string,planSha256?:string,nextBefore?:number}
export default function ReleaseReview({deploymentId}:{deploymentId:string}) {
  const deploy=useWorkspacePermission('Deploy'),query=useWorkspacePermission('Query'),approve=useWorkspacePermission('Approve')
  const [record,setRecord]=useState<Record>(),[kind,setKind]=useState('Comment'),[body,setBody]=useState(''),[decision,setDecision]=useState('Ready'),[ticketUrl,setTicketUrl]=useState(''),[canReview,setCanReview]=useState(false),[busy,setBusy]=useState(false),[error,setError]=useState('')
  const mutation=useRef<{signature:string,id:string}>()
  async function load(before?:number){const result=await apiFetch(`/api/deployments/${deploymentId}/reviews${before?`?before=${before}`:''}`);if(!result || Array.isArray(result)){setRecord({items:[]});return}setRecord(current=>before&&current?{...result,items:[...current.items,...result.items]}:result)}
  useEffect(()=>{load().catch(e=>setError(e.message));getCurrentUser().then(user=>setCanReview(approve&&user.canApprove)).catch(()=>{})},[deploymentId,approve])
  async function add(){if(!record)return;setBusy(true);setError('');try{
    const entry={kind,body,decision:kind==='Decision'?decision:undefined,ticketUrl:kind==='Ticket'?ticketUrl:undefined,releaseSha256:record.releaseSha256,planSha256:record.planSha256},signature=JSON.stringify(entry)
    if(mutation.current?.signature!==signature)mutation.current={signature,id:crypto.randomUUID()}
    await apiFetch(`/api/deployments/${deploymentId}/reviews`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({...entry,clientMutationId:mutation.current.id})});setBody('');setTicketUrl('');mutation.current=undefined;await load()
  }catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  async function download(){setBusy(true);setError('');try{const response=await workspaceFetch(`/api/deployments/${deploymentId}/evidence`);if(!response.ok)throw new Error('Evidence export is unavailable for this scope.');const url=URL.createObjectURL(await response.blob()),link=document.createElement('a');link.href=url;link.download=`deployment-${deploymentId}-evidence.json`;link.click();setTimeout(()=>URL.revokeObjectURL(url),1000)}catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  if(!(deploy||query||approve))return null
  return <details className="template-panel"><summary>Team review and release record</summary><section aria-label="Team review and release record"><p className="hint">Comments, decisions, tickets and notes are append-only and bound to this run’s release and plan hashes. Reviewer decisions are advisory. Use the approval controls to authorize execution. Exclude secrets and copied data.</p>
    {record&&<><p className="hint" style={{overflowWrap:'anywhere'}}>Release {record.releaseSha256 ?? 'unavailable on legacy record'} · Plan {record.planSha256 ?? 'unavailable on legacy record'}</p>
      <ol>{[...record.items].reverse().map(entry=><li key={entry.id}><strong>{entry.kind}{entry.decision?`: ${entry.decision}`:''}</strong> · {entry.authorName} · {new Date(entry.createdAtUtc).toLocaleString()}<p style={{whiteSpace:'pre-wrap',overflowWrap:'anywhere'}}>{entry.body}</p>{entry.ticketUrl&&<a href={entry.ticketUrl} target="_blank" rel="noopener noreferrer">Open linked ticket</a>}</li>)}</ol>
      {record.nextBefore&&<button className="btn nav-button" disabled={busy} onClick={()=>load(record.nextBefore).catch(e=>setError(e.message))}>Load earlier review records</button>}
      <label>Review entry kind<select className="select" aria-label="Review entry kind" value={kind} onChange={e=>setKind(e.target.value)}><option value="Comment">Comment</option>{canReview&&<option value="Decision">Advisory reviewer decision</option>}{deploy&&<><option value="Ticket">Ticket link</option><option value="ReleaseNotes">Release notes</option></>}</select></label>
      {kind==='Decision'&&<label>Advisory decision<select className="select" aria-label="Advisory decision" value={decision} onChange={e=>setDecision(e.target.value)}><option value="Ready">Ready for approval review</option><option value="ChangesRequested">Changes requested</option><option value="Abstain">Abstain</option></select></label>}
      {kind==='Ticket'&&<label>HTTPS ticket URL<input className="input" value={ticketUrl} maxLength={2000} onChange={e=>setTicketUrl(e.target.value)}/></label>}
      <label>Review text<textarea className="textarea" value={body} maxLength={8000} onChange={e=>setBody(e.target.value)}/></label><div className="button-row"><button className="btn" disabled={busy||!body.trim()||kind==='Ticket'&&!ticketUrl} onClick={add}>Add review record</button><button className="btn nav-button" disabled={busy} onClick={()=>load().catch(e=>setError(e.message))}>Refresh review records</button>{query&&<button className="btn nav-button" disabled={busy} onClick={download}>Download joined release evidence</button>}</div>
    </>}{error&&<p role="alert">{error}</p>}
  </section></details>
}
