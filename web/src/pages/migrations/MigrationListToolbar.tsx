import { useRef } from 'react'

type Props = {
  filter: string
  onFilterChange: (filter: string) => void
  // How many rows the filter leaves, and how many exist before it.
  visibleCount: number
  totalCount: number
  loading: boolean
  listError: string
}

export default function MigrationListToolbar({ filter, onFilterChange, visibleCount, totalCount, loading, listError }: Props) {
  const input = useRef<HTMLInputElement>(null)
  const filtered = !!filter.trim()
  function clear() { onFilterChange(''); input.current?.focus() }

  return <div className="migration-list-toolbar">
    <label className="migration-filter">Filter by file name or version
      <input ref={input} className="input" type="search" value={filter} onChange={event => onFilterChange(event.target.value)} placeholder="Search file, ID, topic or version group…" />
    </label>
    <div className="migration-list-summary">
      <span className="hint" aria-live="polite">{loading ? 'Loading migrations…' : listError ? 'Migration list unavailable' : filtered ? `${visibleCount} of ${totalCount} migrations` : `${totalCount} ${totalCount===1?'migration':'migrations'}`}</span>
      {filter && <button className="btn nav-button" onClick={clear}>Clear filter</button>}
    </div>
  </div>
}
