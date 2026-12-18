import { useEffect, useRef, useState } from 'react'
import { apiFetch } from './api'
import { errorMessage } from './errors'

export function useAccountPreference<T>(key:string, defaults:T, normalize:(value:any)=>T = value=>value) {
  const [value,setValue] = useState<T>(defaults)
  const [error,setError] = useState('')
  const [ready,setReady] = useState(false)
  const revision = useRef<string | null>(null)
  const saved = useRef('')
  const writing = useRef(false)
  const latest = useRef(value)
  const live=useRef(true)
  useEffect(()=>()=>{live.current=false},[])
  latest.current = value
  useEffect(()=>{
    let active=true
    apiFetch(`/api/account/preferences/${key}`).then(result=>{
      if (!active) return
      const next = result.value == null ? defaults : normalize(result.value)
      revision.current=result.revision; saved.current=JSON.stringify(next); setValue(next); setReady(true)
    }).catch(e=>{if(active)setError(e.message)})
    return ()=>{active=false}
  },[key])
  useEffect(()=>{
    if (!ready || error) return
    void (async()=>{
      if (writing.current) return
      writing.current=true
      try {
        while (live.current && saved.current!==JSON.stringify(latest.current)) {
          const snapshot=latest.current
          const result=await apiFetch(`/api/account/preferences/${key}`,{method:'PUT',keepalive:true,headers:{'Content-Type':'application/json'},body:JSON.stringify({value:snapshot,revision:revision.current})})
          revision.current=result.revision; saved.current=JSON.stringify(snapshot)
        }
      } catch(e) {setError(errorMessage(e, 'Could not save account preferences.'))}
      finally {writing.current=false}
    })()
  },[value,ready,error,key])
  return {value,setValue,error,ready}
}
