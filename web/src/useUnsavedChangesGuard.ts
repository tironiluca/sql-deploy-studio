import { useEffect } from 'react'

// While `dirty`, the browser warns before the tab is closed or reloaded. The returned check is for
// leaving inside the app: it is true when nothing is unsaved or the person agrees to discard it.
export function useUnsavedChangesGuard(dirty: boolean, question: string) {
  useEffect(() => {
    if (!dirty) return
    const warn = (event: BeforeUnloadEvent) => { event.preventDefault(); event.returnValue = '' }
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [dirty])
  return () => !dirty || window.confirm(question)
}
