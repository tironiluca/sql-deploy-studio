import { navigationGroups, type AppPage } from '../../src/components/AppNavigation'
import { createBackend } from './backend/server'

// Runs the real application against sample databases in this page. The application reads its page list when
// it loads, so the list is trimmed and the backend is in place before it is imported.
const pages:AppPage[] = ['query', 'fleet', 'deploy', 'approvals', 'history', 'schemaCompare', 'schemaSnapshots']
for (const group of navigationGroups) group.items = group.items.filter(item => pages.includes(item.id))
navigationGroups.splice(0, navigationGroups.length, ...navigationGroups.filter(group => group.items.length))

const backend = createBackend({ startPage:'query' })
window.fetch = (input, init) => backend.fetch(input instanceof Request ? input.url : String(input), init)

document.getElementById('reset-demo')!.addEventListener('click', () => window.location.reload())
const guide = document.getElementById('demo-guide') as HTMLDetailsElement
guide.addEventListener('click', event => { if ((event.target as Element).closest('a')) guide.open = false })
document.addEventListener('click', event => { if (!guide.contains(event.target as Node)) guide.open = false })
guide.addEventListener('keydown', event => { if (event.key === 'Escape') { guide.open = false; guide.querySelector('summary')!.focus() } })

void import('../../src/main')
