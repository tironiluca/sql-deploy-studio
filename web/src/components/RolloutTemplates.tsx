import {useEffect,useState} from 'react'
import {apiFetch,type QueryParameter} from '../api'
import {useWorkspace} from '../workspace'
import QueryParameters from './QueryParameters'

type Setup={label:string,mode:'Apply'|'DryRunCompile'|'DryRunTransaction'|'Rollback',versions:string[],toVersion:string,stages:{name:string,targetIds:string[]}[]}
type Definition={release:{name:string,versions:string[],parameters?:QueryParameter[],dependencies?:{version:string,requires:string[]}[]},mode:Setup['mode'],toVersion?:string,stages:Setup['stages']}
type Template={id:string,name:string,revision:string,definition:Definition}
export default function RolloutTemplates({setup,valid,onLoad,onCreated}:{setup:Setup,valid:boolean,onLoad:(setup:Setup)=>void,onCreated:(id:string)=>void}) {
  const {session}=useWorkspace(),project=session.workspaceId.startsWith('project:')
  const [items,setItems]=useState<Template[]>([]),[selected,setSelected]=useState(''),[name,setName]=useState(''),[parameters,setParameters]=useState<QueryParameter[]>([]),[values,setValues]=useState<Record<string,string|null>>({}),[requires,setRequires]=useState<Record<string,string>>({}),[releaseId,setReleaseId]=useState(''),[busy,setBusy]=useState(false),[error,setError]=useState(''),[message,setMessage]=useState(''),[runKey,setRunKey]=useState('')
  const current=items.find(item=>item.id===selected)
  async function load(){const result=await apiFetch('/api/templates');setItems(Array.isArray(result)?result:[]);return result as Template[]}
  useEffect(()=>{if(project)load().catch(e=>setError(e.message))},[project])
  function choose(id:string){setSelected(id);setValues({});setRunKey('');setMessage('');const item=items.find(t=>t.id===id);setName(item?.name ?? '');setParameters(item?.definition.release.parameters ?? []);setRequires(Object.fromEntries((item?.definition.release.dependencies ?? []).map(d=>[d.version,d.requires.join(', ')])));if(item)onLoad({label:item.name,mode:item.definition.mode,versions:item.definition.release.versions,toVersion:item.definition.toVersion ?? '',stages:item.definition.stages})}
  async function save(){setBusy(true);setError('');try{
    const definition={...current?.definition,release:{...current?.definition.release,name:name.trim(),versions:setup.versions,parameters,dependencies:setup.versions.filter(v=>requires[v]?.trim()).map(version=>({version,requires:requires[version].split(',').map(s=>s.trim()).filter(Boolean)}))},mode:setup.mode,toVersion:setup.mode==='Rollback'?setup.toVersion:undefined,stages:setup.stages}
    const result=await apiFetch(current?`/api/templates/${current.id}`:'/api/templates',{method:current?'PUT':'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({name,definition,revision:current?.revision})});await load();setSelected(result.id);setRunKey('');setMessage('Template saved. Enter nonsecret parameter values when creating a reviewed run.')
  }catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  async function start(){if(!current)return;setBusy(true);setError('');const key=runKey || `template-${crypto.randomUUID()}`;setRunKey(key);try{
    const result=await apiFetch(`/api/templates/${current.id}/runs`,{method:'POST',headers:{'Content-Type':'application/json','Idempotency-Key':key},body:JSON.stringify({revision:current.revision,parameters:values,releaseId:releaseId.trim()||undefined})});onCreated(result.pipelineId);setMessage('Reviewed pipeline created. Its first change stage awaits the normal approval process.');setValues({})
  }catch(e){setError((e as Error).message)}finally{setBusy(false)}}
  if(!project)return <p className="hint">Saved rollout templates are available in project workspaces.</p>
  const changed=current && JSON.stringify(parameters)!==JSON.stringify(current.definition.release.parameters ?? [])
  return <details className="template-panel"><summary>Saved rollout templates</summary><section aria-label="Saved rollout templates"><p className="hint">Save the current stages and explicit migration selection as a project definition. Every run freezes its SQL, dependencies, typed values and fresh plans for normal review. Values are excluded from saved templates.</p>
    <label>Saved template<select className="select" aria-label="Saved template" value={selected} onChange={e=>choose(e.target.value)}><option value="">New template</option>{items.map(item=><option key={item.id} value={item.id}>{item.name}</option>)}</select></label>
    <label>Template name<input className="input" maxLength={100} value={name} onChange={e=>setName(e.target.value)}/></label>
    <QueryParameters definitions={parameters} values={values} onDefinitions={p=>{setParameters(p);setRunKey('')}} onValues={v=>{setValues(v);setRunKey('')}} disabled={busy}/>
    <fieldset><legend>Migration dependencies</legend>{setup.versions.map(version=><label key={version}>{version} requires versions (comma separated)<input className="input" value={requires[version] ?? ''} onChange={e=>setRequires({...requires,[version]:e.target.value})}/></label>)}</fieldset>
    <button className="btn" disabled={busy||!valid||!setup.versions.length||!name.trim()} onClick={save}>{current?'Update saved template':'Save current rollout as template'}</button>
    {current&&<><p>Saved definition: {current.definition.stages.map(s=>`${s.name} (${s.targetIds.length} connections)`).join(' → ')}; versions {current.definition.release.versions.join(', ')}.</p><label>Existing immutable release ID (optional)<input className="input" value={releaseId} onChange={e=>{setReleaseId(e.target.value);setRunKey('')}}/></label><p className="hint">Leave empty to freeze current drafts. Supply an existing release to promote the same artifact; its definitions must match the template.</p><button className="btn" disabled={busy||!!changed} onClick={start}>Create reviewed pipeline from template</button>{changed&&<p>Save the changed parameter definitions before creating a run.</p>}</>}
    {error&&<p role="alert">{error}</p>}{message&&<p role="status">{message}</p>}
  </section></details>
}
