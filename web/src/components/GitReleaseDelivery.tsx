import {useEffect,useState} from 'react'
import {apiFetch,listMigrations,type MigrationFile} from '../api'
import {useWorkspacePermission} from '../workspace'

type Delivery={id:string,fingerprint:string,title:string,status:string,reviewBranch:string,pullRequestUrl?:string}
export default function GitReleaseDelivery() {
  const canPublish=useWorkspacePermission('ManageConnections')
  const [credentials,setCredentials]=useState<{id:string,repositoryUrl:string,disabled:boolean}[]>([]),[credentialId,setCredentialId]=useState(''),[commit,setCommit]=useState(''),[manifest,setManifest]=useState('release.json'),[branch,setBranch]=useState('main'),[title,setTitle]=useState('Review generated migrations')
  const [files,setFiles]=useState<MigrationFile[]>([]),[selected,setSelected]=useState<string[]>([]),[deliveries,setDeliveries]=useState<Delivery[]>([]),[busy,setBusy]=useState(false),[error,setError]=useState(''),[message,setMessage]=useState('')
  useEffect(()=>{Promise.all([apiFetch('/api/workspace/repository-credentials'),listMigrations(),canPublish?apiFetch('/api/git-releases/reviews'):Promise.resolve([])]).then(([credentials,files,deliveries])=>{setCredentials(Array.isArray(credentials)?credentials.filter((c:{disabled:boolean})=>!c.disabled):[]);setFiles(Array.isArray(files)?files:[]);setDeliveries(Array.isArray(deliveries)?deliveries:[])}).catch(e=>setError(e.message))},[])
  async function act(kind:'import'|'prepare'|'publish',delivery?:Delivery){setBusy(true);setError('');setMessage('');try {
    if(kind==='import'){const release=await apiFetch('/api/git-releases/import',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({credentialId,commit,manifestPath:manifest})});setMessage(`Imported immutable release ${release.id} · SHA-256 ${release.sha256}. Select this release in Deploy for planning and approval.`)}
    if(kind==='prepare'){const value=await apiFetch('/api/git-releases/reviews',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({credentialId,baseCommit:commit,targetBranch:branch,title,files:files.filter(f=>selected.includes(f.file)).map(f=>({file:f.file,revision:f.revision}))})});setDeliveries([value,...deliveries]);setMessage('Review payload frozen. Publish explicitly to create its branch and draft pull request.')}
    if(kind==='publish'&&delivery){const value=await apiFetch(`/api/git-releases/reviews/${delivery.id}/publish`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({fingerprint:delivery.fingerprint})});setDeliveries(deliveries.map(d=>d.id===value.id?value:d));setMessage('Review branch and draft pull request published.')}
  }catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  return <details><summary>Git release sources and review branches</summary><p className="hint">Executable releases are imported from a pinned commit. Observed-schema Git Sync stays separate. Publishing creates a dedicated review branch and draft PR; merging and release approval are separate actions.</p>
    <label>Repository credential<select className="select" aria-label="Release repository credential" value={credentialId} onChange={e=>setCredentialId(e.target.value)}><option value="">Choose…</option>{credentials.map(c=><option key={c.id} value={c.id}>{c.repositoryUrl}</option>)}</select></label>
    <label>Pinned commit SHA<input className="input" value={commit} maxLength={64} onChange={e=>setCommit(e.target.value)}/></label><label>Release manifest path<input className="input" value={manifest} onChange={e=>setManifest(e.target.value)}/></label>
    <button className="btn" disabled={busy || !credentialId || !/^(?:[a-f\d]{40}|[a-f\d]{64})$/i.test(commit)} onClick={()=>act('import')}>Import pinned release</button>
    <h4>Publish migration drafts for review</h4><label>PR target branch<input className="input" value={branch} onChange={e=>setBranch(e.target.value)}/></label><label>PR title<input className="input" value={title} maxLength={200} onChange={e=>setTitle(e.target.value)}/></label>
    {files.map(file=><label className="schema-toggle" key={file.file}><input type="checkbox" checked={selected.includes(file.file)} onChange={e=>setSelected(e.target.checked?[...selected,file.file]:selected.filter(f=>f!==file.file))}/>{file.file}</label>)}
    <button className="btn" disabled={!canPublish || busy || !credentialId || !selected.length || !/^(?:[a-f\d]{40}|[a-f\d]{64})$/i.test(commit)} onClick={()=>act('prepare')}>Freeze selected files for Git review</button>
    {deliveries.map(delivery=><div key={delivery.id}><strong>{delivery.title}</strong><p>{delivery.status} · {delivery.reviewBranch}</p>{delivery.pullRequestUrl?<a href={delivery.pullRequestUrl} target="_blank" rel="noreferrer">Open draft pull request</a>:<button className="btn nav-button" disabled={busy} onClick={()=>act('publish',delivery)}>Publish review branch and draft PR</button>}</div>)}
    {error&&<p role="alert">{error}</p>}{message&&<p role="status">{message}</p>}
  </details>
}
