import React from 'react'
import { createRoot } from 'react-dom/client'
import App from './App'
import { WorkspaceProvider } from './workspace'
import { SqlPreferencesProvider, useSqlPreferences } from './sql/preferences'
import { ThemeProvider } from './theme/preferences'
import { AppPreferencesProvider, useAppPreferences } from './appPreferences'
import { initializeStandaloneSession } from './standaloneSession'

initializeStandaloneSession()
createRoot(document.getElementById('root')!).render(
  <WorkspaceProvider><ThemeProvider><SqlPreferencesProvider><AppPreferencesProvider><ReadyApp /></AppPreferencesProvider></SqlPreferencesProvider></ThemeProvider></WorkspaceProvider>
)
function ReadyApp(){
  const {accountReady,accountError}=useSqlPreferences()
  const app=useAppPreferences()
  return (accountReady || accountError) && (app.ready || app.error) ? <App/> : <div className="card" role="status">Loading account settings…</div>
}
