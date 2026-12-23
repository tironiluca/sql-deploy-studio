import { useEffect, useRef } from 'react'

export type AppPage = 'dashboard' | 'targets' | 'deploy' | 'migrations' | 'pipelines' | 'import' | 'history' | 'fleet' | 'query' | 'approvals' | 'schemaCompare' | 'schemaSnapshots' | 'schemaPolling' | 'databaseClone' | 'referenceData' | 'mcp' | 'settings'

interface NavigationItem {
  id: AppPage
  label: string
  icon: string
}

export const navigationGroups: { label: string; items: NavigationItem[] }[] = [
  { label: 'Workspace', items: [
    {id:'dashboard',label:'Dashboard',icon:'M3 3h7v7H3Zm11 0h7v5h-7ZM3 14h7v7H3Zm11-2h7v9h-7Z'},
    { id: 'targets', label: 'Available Connections', icon: 'M20 6c0 2.2-3.6 4-8 4S4 8.2 4 6s3.6-4 8-4 8 1.8 8 4ZM4 6v12c0 2.2 3.6 4 8 4s8-1.8 8-4V6M4 12c0 2.2 3.6 4 8 4s8-1.8 8-4' },
    { id: 'query', label: 'Query', icon: 'm8 7-5 5 5 5m8-10 5 5-5 5m-3-13-2 20' },
    { id: 'fleet', label: 'Fleet', icon: 'M3 3h7v7H3Zm11 0h7v7h-7ZM3 14h7v7H3Zm11 0h7v7h-7Z' },
  ] },
  { label: 'Deployments', items: [
    { id: 'deploy', label: 'Deploy', icon: 'm12 3 7 7h-4v7H9v-7H5ZM5 17v4h14v-4' },
    { id: 'migrations', label: 'Migration Scripts', icon: 'M14 3H5v18h14V8Zm0 0v5h5M8 12h8m-8 4h6' },
    { id: 'approvals', label: 'Approvals', icon: 'm12 2 8 4v6c0 5-8 10-8 10S4 17 4 12V6Zm-4 10 3 3 5-6' },
    { id: 'pipelines', label: 'Pipelines', icon: 'M2 9h6v6H2Zm14 0h6v6h-6ZM8 12h8m-5-3 3 3-3 3' },
    { id: 'history', label: 'History', icon: 'M3 11a9 9 0 1 1 2 7M3 4v7h7m2-4v5l3 2' },
  ] },
  { label: 'Schema & data', items: [
    { id: 'referenceData', label: 'Reference Data', icon: 'M3 4h18v16H3ZM3 10h18M9 4v16' },
    { id: 'schemaCompare', label: 'Schema Compare', icon: 'M3 5h7v14H3Zm11 0h7v14h-7ZM6 9h1m-1 4h1m10-4h1m-1 7h1' },
    { id: 'schemaSnapshots', label: 'Schema Snapshots', icon: 'M8 3h13v13H8ZM3 8v13h13M11 7h7m-7 4h5' },
    { id: 'schemaPolling', label: 'Git Sync', icon: 'M7 3a2 2 0 1 1 0 4 2 2 0 0 1 0-4Zm0 14a2 2 0 1 1 0 4 2 2 0 0 1 0-4Zm10-9a2 2 0 1 1 0 4 2 2 0 0 1 0-4ZM7 7v10m10-5a7 7 0 0 1-7 7H9' },
    { id: 'databaseClone', label: 'Clone Database', icon: 'M8 8h13v13H8ZM3 16V3h13M12 14h5m-5 3h5' },
  ] },
  { label: 'Administration', items: [
    { id: 'import', label: 'Import JSON', icon: 'M14 3H4v18h16V9M14 3v6h6m-8 2v7m-3-3 3 3 3-3' },
    { id: 'mcp', label: 'MCP', icon: 'm9 7 4-4a4 4 0 0 1 6 6l-4 4m0 4-4 4a4 4 0 0 1-6-6l4-4m0 4 6-6' },
    { id: 'settings', label: 'Settings', icon: 'M4 7h16M4 17h16M8 4v6m8 4v6' },
  ] },
]

export function isAppPage(value: unknown): value is AppPage {
  return navigationGroups.some(group => group.items.some(item => item.id === value))
}

export function pageFromHash(): AppPage | undefined {
  const hash = window.location.hash.replace(/^#\/?/, '')
  return navigationGroups.flatMap(group => group.items).find(item => item.id === hash)?.id
}

function Icon({ path }: { path: string }) {
  return <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={path} /></svg>
}

interface Props {
  browserSession?:boolean
  page: AppPage
  collapsed: boolean
  mobileOpen: boolean
  onNavigate: (page: AppPage) => void
  onToggleCollapsed: () => void
  onCloseMobile: () => void
}

export default function AppNavigation({ browserSession, page, collapsed, mobileOpen, onNavigate, onToggleCollapsed, onCloseMobile }: Props) {
  const drawer = useRef<HTMLDialogElement>(null)

  useEffect(() => {
    if (!mobileOpen) {
      drawer.current?.close()
      return
    }
    drawer.current?.showModal()
    const previousOverflow = document.body.style.overflow
    document.body.style.overflow = 'hidden'
    const media = window.matchMedia('(min-width: 901px)')
    const closeOnDesktop = () => { if (media.matches) onCloseMobile() }
    media.addEventListener('change', closeOnDesktop)
    return () => {
      document.body.style.overflow = previousOverflow
      media.removeEventListener('change', closeOnDesktop)
    }
  }, [mobileOpen, onCloseMobile])

  function navigate(next: AppPage, mobile: boolean) {
    onNavigate(next)
    if (mobile) {
      drawer.current?.close()
      onCloseMobile()
      document.getElementById('main-content')?.focus()
    }
  }

  function brand(mobile = false) {
    return <div className="sidebar-brand">
      <img className="app-icon" src={`${import.meta.env.BASE_URL}sql-deploy-icon.svg`} alt="" aria-hidden="true" />
      <span className="sidebar-brand-name">SQL Deploy</span>
      {mobile && <button type="button" className="navigation-icon-button drawer-close" aria-label="Close navigation" onClick={onCloseMobile}><Icon path="m6 6 12 12M6 18 18 6" /></button>}
    </div>
  }

  const signOut = browserSession && <form method="post" action="/auth/sign-out" onSubmit={() => {
    if ('BroadcastChannel' in window) {
      const channel = new BroadcastChannel('sql-deploy-session')
      channel.postMessage('sign-out')
      channel.close()
    }
  }}>
    <button className="sidebar-link" aria-label="Sign out" title="Sign out">
      <Icon path="M10 4H4v16h6m-1-8h12m-5-5 5 5-5 5" /><span className="sidebar-link-label">Sign out</span>
    </button>
  </form>

  function menu(mobile = false) {
    return <nav className="sidebar-menu" aria-label="Main navigation">
      {navigationGroups.map(group => <section className="sidebar-group" key={group.label} aria-label={group.label}>
        <h2 className="sidebar-group-heading">{group.label}</h2>
        <ul>{group.items.map(item => <li key={item.id}>
          <button type="button" className={`sidebar-link${page === item.id ? ' is-active' : ''}`} aria-label={item.label}
            aria-current={page === item.id ? 'page' : undefined} title={collapsed && !mobile ? item.label : undefined} onClick={() => navigate(item.id, mobile)}>
            <Icon path={item.icon} /><span className="sidebar-link-label">{item.label}</span>
          </button>
        </li>)}</ul>
      </section>)}
    </nav>
  }

  return <>
    <aside className="app-sidebar" aria-label="Application sidebar">
      {brand()}
      {menu()}
      <div className="sidebar-footer">
        {signOut}
        <button type="button" className="sidebar-collapse" onClick={onToggleCollapsed} aria-label={collapsed ? 'Expand sidebar' : 'Collapse sidebar'} title={collapsed ? 'Expand sidebar' : undefined}>
          <Icon path={collapsed ? 'm9 6 6 6-6 6' : 'm15 6-6 6 6 6'} /><span className="sidebar-link-label">Collapse sidebar</span>
        </button>
      </div>
    </aside>
    <dialog ref={drawer} id="mobile-navigation" className="navigation-drawer" aria-label="Navigation" onCancel={onCloseMobile} onClose={onCloseMobile} onClick={event => { if (event.target === event.currentTarget) onCloseMobile() }}>
      <div className="navigation-drawer-content">
        {brand(true)}
        {menu(true)}
        {signOut && <div className="sidebar-footer">{signOut}</div>}
      </div>
    </dialog>
  </>
}
