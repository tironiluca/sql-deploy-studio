const storageKey = 'sql-deploy-local-session'
let session: string | null = null

export function initializeStandaloneSession() {
  if (window.location.hostname !== '127.0.0.1' || window.location.protocol !== 'http:') return
  const launch = /^#local-session=([A-F0-9]{64})$/.exec(window.location.hash)
  if (launch) {
    session = launch[1]
    window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search)
  }
  try {
    if (session) window.sessionStorage.setItem(storageKey, session)
    else session = window.sessionStorage.getItem(storageKey)
  } catch { /* The active tab can still use the in-memory session. */ }
}

export function standaloneSessionHeaders(): Record<string, string> | undefined {
  if (session) return { 'X-SqlDeploy-Local-Session': session }
}
