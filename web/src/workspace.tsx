import { createContext, useContext, useEffect, useState, type ReactNode } from 'react'
import { apiFetch, setActiveWorkspace } from './api'
import { APP_PREFERENCE_KEY, normalizeAppPreferences } from './appPreferences'

export type Workspace = { id:string, name:string, permissions:string }
export type Session = { userId:string, name:string, workspaceId:string, isAdministrator:boolean, workspaces:Workspace[], canMigrateLegacy?:boolean, legacyImported?:boolean, legacyDestroyed?:boolean, directorySharingAvailable?:boolean, browserSession?:boolean }
const WorkspaceContext = createContext<{ session:Session, select:(id:string)=>void, reload:()=>Promise<void> } | null>(null)

export function WorkspaceProvider({children}:{children:ReactNode}) {
  const [session,setSession] = useState<Session>()
  const [error,setError] = useState('')
  const [expired,setExpired] = useState(false)
  const [switching,setSwitching]=useState(false)
  function apply(next:Session) { setActiveWorkspace(next.workspaceId); setSession(next) }
  async function reload() { apply(await apiFetch('/api/workspace/session') as Session) }
  // The first load opens the user's default workspace. An unreadable preference or a workspace
  // that is no longer available falls back to the server's choice instead of blocking sign-in.
  async function start() {
    const [first,stored] = await Promise.all([
      apiFetch('/api/workspace/session') as Promise<Session>,
      apiFetch(`/api/account/preferences/${APP_PREFERENCE_KEY}`).catch(()=>undefined),
    ])
    const preferred=normalizeAppPreferences(stored?.value).defaultWorkspace
    if (!preferred || preferred===first.workspaceId || !first.workspaces.some(w=>w.id===preferred)) return apply(first)
    apply(await (apiFetch('/api/workspace/session',{headers:{'X-SqlDeploy-Workspace':preferred}}) as Promise<Session>).catch(()=>first))
  }
  useEffect(() => {
    function expire() { setActiveWorkspace(''); setExpired(true) }
    window.addEventListener('sql-deploy-sign-in-required', expire)
    start().catch(e=>setError(e.message))
    return () => window.removeEventListener('sql-deploy-sign-in-required', expire)
  }, [])
  useEffect(() => {
    if (!session?.browserSession) return
    const channel = 'BroadcastChannel' in window ? new BroadcastChannel('sql-deploy-session') : null
    if (channel) channel.onmessage = () => { setActiveWorkspace(''); setExpired(true) }
    function restored(event:PageTransitionEvent) { if (event.persisted) window.location.reload() }
    window.addEventListener('pageshow', restored)
    return () => { channel?.close(); window.removeEventListener('pageshow', restored) }
  }, [session?.browserSession])
  async function select(id:string) {
    setSwitching(true);setError('')
    try {
      const next=await apiFetch('/api/workspace/session',{headers:{'X-SqlDeploy-Workspace':id}}) as Session
      setActiveWorkspace(next.workspaceId);setSession(next)
    } catch(e){setError((e as Error).message)}finally{setSwitching(false)}
  }
  if (expired) return <div className="card" role="alert">Your session has ended. <a className="btn" href="/auth/login">Sign in again</a></div>
  if(switching)return <div className="card" role="status">Switching workspace…</div>
  if (!session) return <div className="card" role={error ? 'alert':'status'}>{error || 'Loading your workspace…'}{error && <button className="btn" onClick={()=>{setError('');start().catch(e=>setError(e.message))}}>Retry</button>}</div>
  return <WorkspaceContext.Provider value={{session,select,reload}}>{error && <p role="alert">{error}</p>}{children}</WorkspaceContext.Provider>
}

export function useWorkspace() {
  const context = useContext(WorkspaceContext)
  if (!context) throw new Error('WorkspaceProvider is required.')
  return context
}

export function hasWorkspacePermission(permissions:string, permission:string) {
  return permissions==='All' || permissions.split(',').map(p=>p.trim()).includes(permission)
}

export function useWorkspacePermission(permission:string) {
  const {session}=useWorkspace()
  return hasWorkspacePermission(session.workspaces.find(w=>w.id===session.workspaceId)?.permissions ?? '', permission)
}

export function WorkspaceSelector() {
  const {session,select} = useWorkspace()
  const selected=session.workspaces.find(workspace=>workspace.id===session.workspaceId)
  return <div className="workspace-selector"><label className="workspace-selector-label" htmlFor="active-workspace">Workspace</label><select id="active-workspace" className="select" aria-label="Active workspace" title={selected?.name} value={session.workspaceId} onChange={e=>select(e.target.value)}>
    {session.workspaces.map(workspace=><option key={workspace.id} value={workspace.id}>{workspace.name}</option>)}
  </select><small className="workspace-user" title={session.name}>{session.name}</small></div>
}
