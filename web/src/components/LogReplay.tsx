import {useEffect,useRef,useState} from 'react'
import * as api from '../api'

type Entry={id:string,cursor:number,targetId:string,level:string,message:string,timestamp:string}
export default function LogReplay({deploymentId,reconnect=0}:{deploymentId:string,reconnect?:number}){
  const [open,setOpen]=useState(false),[entries,setEntries]=useState<Entry[]>([]),[more,setMore]=useState(false),[error,setError]=useState(''),[busy,setBusy]=useState(false),[trimmed,setTrimmed]=useState(false)
  const cursor=useRef(0),loading=useRef(false)
  async function load(){if(loading.current)return;loading.current=true;setBusy(true);setError('');try{const page=await api.apiFetch(`/api/deployments/${deploymentId}/log-replay?after=${cursor.current}&limit=500`);if(!Array.isArray(page.entries))return;cursor.current=page.nextCursor;setMore(page.hasMore);setEntries(previous=>{const merged=[...previous,...page.entries.filter((e:Entry)=>!previous.some(p=>p.id===e.id))];if(merged.length>5000)setTrimmed(true);return merged.slice(-5000)})}catch(e){setError((e as Error).message)}finally{setBusy(false);loading.current=false}}
  useEffect(()=>{if(!open)return;void load();const timer=setInterval(load,3000);return()=>clearInterval(timer)},[open,reconnect,deploymentId])
  return <details onToggle={e=>setOpen(e.currentTarget.open)}><summary>Replay retained deployment logs</summary><p className="hint">Reads authorized persisted entries after the last cursor, including after reconnect. Retention and bounded SQL output can omit original output. This viewer keeps the latest 5,000 replayed entries.</p>{error&&<p role="alert">{error}</p>}{trimmed&&<p>Earlier entries were removed from this viewer.</p>}<pre className="log" aria-label="Replayed deployment logs">{entries.map(e=><span key={e.id}>[{new Date(e.timestamp).toLocaleTimeString()}] [{e.targetId}] [{e.level}] {e.message}{'\n'}</span>)}</pre><button className="btn nav-button" disabled={busy} onClick={load}>{busy?'Reading retained logs…':more?'Load next retained entries':'Check for retained entries'}</button></details>
}
