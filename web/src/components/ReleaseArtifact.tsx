import { useState } from 'react'
import { apiFetch } from '../api'

export default function ReleaseArtifact({deploymentId}:{deploymentId:string}) {
  const [artifact,setArtifact]=useState<{id:string,name:string,sha256:string,contentJson:string,document:any}>()
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  async function load() {
    setBusy(true);setError('')
    try {setArtifact(await apiFetch(`/api/deployments/${deploymentId}/release`))}
    catch(e){setError((e as Error).message)}finally{setBusy(false)}
  }
  function download() {
    if(!artifact)return
    const url=URL.createObjectURL(new Blob([artifact.contentJson],{type:'application/json'}))
    const link=document.createElement('a');link.href=url;link.download=`release-${artifact.id}.json`;link.click();setTimeout(()=>URL.revokeObjectURL(url),1000)
  }
  return <section aria-label="Immutable release artifact"><button className="btn nav-button" disabled={busy} onClick={()=>void load()}>View release artifact</button>
    {error && <p role="alert">{error}</p>}
    {artifact && <div><p>Release {artifact.id} · {artifact.name}</p><p className="hint">SHA-256: <code style={{overflowWrap:'anywhere'}}>{artifact.sha256}</code></p><p>{(artifact.document.selectedVersions ?? artifact.document.migrations).length} selected migrations in the frozen library. Draft edits do not change this artifact.</p><button className="btn nav-button" onClick={download}>Export release artifact</button></div>}
  </section>
}
