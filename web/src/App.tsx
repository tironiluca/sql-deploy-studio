import React, { useCallback, useEffect, useRef, useState } from 'react'
import AppNavigation, { isAppPage, navigationGroups, pageFromHash, type AppPage } from './components/AppNavigation'
import { useAppPreferences } from './appPreferences'
import ManualPanel from './components/ManualPanel'
import CredentialSelections from './components/CredentialSelections'
import { useWorkspace, WorkspaceSelector } from './workspace'
import TargetsPage from './pages/TargetsPage'
import DeployPage, { type DeployPreselect } from './pages/DeployPage'
import MigrationsPage from './pages/MigrationsPage'
import ImportPage from './pages/ImportPage'
import HistoryPage from './pages/HistoryPage'
import PipelinesPage from './pages/PipelinesPage'
import QueryPage, { type QueryPreselect } from './pages/QueryPage'
import ApprovalsPage from './pages/ApprovalsPage'
import FleetPage from './pages/FleetPage'
import SchemaComparePage, { type SchemaComparePreselect } from './pages/SchemaComparePage'
import SchemaSnapshotsPage from './pages/SchemaSnapshotsPage'
import SchemaPollingPage from './pages/SchemaPollingPage'
import DatabaseClonePage from './pages/DatabaseClonePage'
import SettingsPage from './pages/SettingsPage'
import McpPage from './pages/McpPage'
import ReferenceDataPage from './pages/ReferenceDataPage'
import DashboardPage from './pages/DashboardPage'
import './styles/dark.css'
import './styles/schemaCompare.css'
import './styles/fleet.css'
import './styles/navigation.css'
import './styles/manual.css'
import './styles/viewport.css'

const SIDEBAR_STORAGE_KEY = 'sqlDeploy.sidebarCollapsed'
function storedSidebarCollapsed() {
  try { return window.localStorage.getItem(SIDEBAR_STORAGE_KEY) === 'true' } catch { return false }
}

export default function App(){
  const {session}=useWorkspace()
  return <WorkspaceApp key={session.workspaceId}/>
}

function WorkspaceApp(){
  const {session}=useWorkspace()
  const {preferences:appPreferences}=useAppPreferences()
  // An address without a page opens the user's start page; an unknown saved page falls back to connections.
  const startPage:AppPage = isAppPage(appPreferences.startPage) ? appPreferences.startPage : 'targets'
  const startPageRef = useRef(startPage)
  startPageRef.current = startPage
  const [initialPage] = useState<AppPage>(() => pageFromHash() ?? startPage)
  const [tab,setTab] = useState<AppPage>(initialPage)
  const [sidebarCollapsed, setSidebarCollapsed] = useState(storedSidebarCollapsed)
  const [mobileNavigationOpen, setMobileNavigationOpen] = useState(false)
  const closeMobileNavigation = useCallback(() => setMobileNavigationOpen(false), [])
  const [manualOpen, setManualOpen] = useState(false)
  const closeManual = useCallback(() => setManualOpen(false), [])
  const [historyDeploymentId,setHistoryDeploymentId] = useState<string>()
  const [deployOpened,setDeployOpened] = useState(initialPage === 'deploy')
  const [migrationsOpened,setMigrationsOpened] = useState(initialPage === 'migrations')
  const [queryOpened,setQueryOpened] = useState(initialPage === 'query')
  const [schemaCompareOpened,setSchemaCompareOpened] = useState(initialPage === 'schemaCompare')
  const [referenceDataOpened,setReferenceDataOpened] = useState(initialPage === 'referenceData')
  const [schemaComparePreselect,setSchemaComparePreselect] = useState<SchemaComparePreselect>()
  const [deployPreselect,setDeployPreselect] = useState<DeployPreselect>()
  const [queryPreselect,setQueryPreselect] = useState<QueryPreselect>()

  useEffect(() => {
    const onHashChange = () => {
      const next = pageFromHash() ?? startPageRef.current
      if (next === 'deploy') setDeployOpened(true)
      if (next === 'migrations') setMigrationsOpened(true)
      if (next === 'query') setQueryOpened(true)
      if (next === 'schemaCompare') setSchemaCompareOpened(true)
      if (next === 'referenceData') setReferenceDataOpened(true)
      setTab(next)
      closeMobileNavigation()
    }
    window.addEventListener('hashchange', onHashChange)
    return () => window.removeEventListener('hashchange', onHashChange)
  }, [])

  const currentGroup = navigationGroups.find(group => group.items.some(item => item.id === tab))!
  const currentPage = currentGroup.items.find(item => item.id === tab)!

  useEffect(() => { document.title = `${currentPage.label} · SQL Deploy` }, [currentPage.label])
  useEffect(() => {
    try { window.localStorage.setItem(SIDEBAR_STORAGE_KEY, String(sidebarCollapsed)) } catch { /* storage unavailable */ }
  }, [sidebarCollapsed])

  function navigate(next: AppPage) {
    if (next === 'deploy') setDeployOpened(true)
    if (next === 'migrations') setMigrationsOpened(true)
    if (next === 'query') setQueryOpened(true)
    if (next === 'schemaCompare') setSchemaCompareOpened(true)
    if (next === 'referenceData') setReferenceDataOpened(true)
    setTab(next)
    if (pageFromHash() !== next) window.location.hash = next
  }

  function openDeploymentHistory(deploymentId: string) {
    setHistoryDeploymentId(deploymentId)
    navigate('history')
  }
  function compareSnapshot(snapshotId: string) {
    setSchemaComparePreselect(current => ({ snapshotId, nonce: (current?.nonce ?? 0) + 1 }))
    navigate('schemaCompare')
  }
  // Open Deploy with migrations selected from the library, Schema Compare, or Fleet.
  function deployVersions(versions: string[]) {
    setDeployPreselect(current => ({ versions, nonce: (current?.nonce ?? 0) + 1 }))
    navigate('deploy')
  }
  function openQuery(sql: string, targetId?: string) {
    setQueryPreselect(current => ({ sql, targetId, nonce: (current?.nonce ?? 0) + 1 }))
    navigate('query')
  }
  return (
    <div className={`app-shell${sidebarCollapsed ? ' sidebar-collapsed' : ''}`}>
      <a className="skip-to-content" href="#main-content" onClick={event => { event.preventDefault(); document.getElementById('main-content')?.focus() }}>Skip to content</a>
      <AppNavigation browserSession={session.browserSession} page={tab} collapsed={sidebarCollapsed} mobileOpen={mobileNavigationOpen} onNavigate={navigate}
        onToggleCollapsed={() => setSidebarCollapsed(value => !value)} onCloseMobile={closeMobileNavigation} />
      <div className="app-workspace">
        <header className="workspace-header">
          <button type="button" className="navigation-icon-button mobile-menu-toggle" aria-label="Open navigation" aria-expanded={mobileNavigationOpen} aria-controls="mobile-navigation" onClick={() => setMobileNavigationOpen(true)}>
            <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden="true"><path d="M4 6h16M4 12h16M4 18h16" /></svg>
          </button>
          <div className="workspace-location"><span>{currentGroup.label}</span><span aria-hidden="true">/</span><h1>{currentPage.label}</h1></div>
          <button type="button" className="manual-button" aria-label="Manual" title={`Manual: how to use ${currentPage.label}`} aria-haspopup="dialog" aria-expanded={manualOpen} onClick={() => setManualOpen(true)}>
            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d="M12 7v14M3 18a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h5a4 4 0 0 1 4 4 4 4 0 0 1 4-4h5a1 1 0 0 1 1 1v13a1 1 0 0 1-1 1h-6a3 3 0 0 0-3 3 3 3 0 0 0-3-3z" /></svg>
            <span className="manual-button-label">Manual</span>
          </button>
          <div className="workspace-context" role="group" aria-label="Workspace context">
            <CredentialSelections/>
            <WorkspaceSelector />
          </div>
        </header>
        <ManualPanel open={manualOpen} page={tab} onClose={closeManual} onNavigate={navigate} />
        <main className="app-content" id="main-content" tabIndex={-1} aria-label={currentPage.label} data-page={tab}>
          {tab==='dashboard' && <DashboardPage/>}
          {tab==='targets' && <TargetsPage/>}
          {deployOpened && <div hidden={tab!=='deploy'}><DeployPage isActive={tab==='deploy'} preselect={deployPreselect} onOpenApprovals={()=>navigate('approvals')} onOpenConnections={()=>navigate('targets')} onOpenHistory={openDeploymentHistory}/></div>}
          {migrationsOpened && <div hidden={tab!=='migrations'}><MigrationsPage isActive={tab==='migrations'} onOpenDeploy={deployVersions}/></div>}
          {tab==='approvals' && <ApprovalsPage onApproved={openDeploymentHistory}/>}
          {tab==='pipelines' && <PipelinesPage/>}
          {tab==='import' && <ImportPage/>}
          {tab==='history' && <HistoryPage initialDeploymentId={historyDeploymentId} onOpenApprovals={()=>navigate('approvals')}/>}
          {tab==='fleet' && <FleetPage onDeployVersions={deployVersions}/>}
          {queryOpened && <div hidden={tab!=='query'}><QueryPage isActive={tab==='query'} preselect={queryPreselect}/></div>}
          {schemaCompareOpened && <div hidden={tab!=='schemaCompare'}><SchemaComparePage isActive={tab==='schemaCompare'} preselect={schemaComparePreselect} onOpenDeploy={deployVersions} onOpenQuery={openQuery}/></div>}
          {referenceDataOpened && <div hidden={tab!=='referenceData'}><ReferenceDataPage onOpenDeploy={deployVersions} onOpenQuery={openQuery}/></div>}
          {tab==='schemaSnapshots' && <SchemaSnapshotsPage onCompare={compareSnapshot}/>}
          {tab==='schemaPolling' && <SchemaPollingPage/>}
          {tab==='databaseClone' && <DatabaseClonePage/>}
          {tab==='mcp' && <McpPage/>}
          {tab==='settings' && <SettingsPage/>}
        </main>
      </div>
    </div>
  )
}
