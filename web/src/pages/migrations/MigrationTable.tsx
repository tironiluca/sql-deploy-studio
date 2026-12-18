import type { Dispatch, SetStateAction } from 'react'
import type * as api from '../../api'

type Props = {
  // The rows to show, already filtered; `totalCount` is how many exist before filtering.
  visible: api.MigrationFile[]
  totalCount: number
  canEdit: boolean
  busy: boolean
  loading: boolean
  listError: string
  selected: string[]
  setSelected: Dispatch<SetStateAction<string[]>>
  onOpen: (file: string, mode: 'view' | 'edit' | 'delete') => void
}

export default function MigrationTable({ visible, totalCount, canEdit, busy, loading, listError, selected, setSelected, onOpen }: Props) {
  const allShown = visible.length>0 && visible.every(m=>selected.includes(m.file))
  const shownSelected = visible.filter(m=>selected.includes(m.file)).length
  return <div className="migration-table-wrapper" role="region" aria-label="Saved migration scripts" tabIndex={0} aria-busy={loading}>
    <table className="table"><thead><tr>{canEdit && <th scope="col" className="migration-select-cell"><input type="checkbox" aria-label="Select all shown migrations" ref={element=>{if(element)element.indeterminate=shownSelected>0 && !allShown}} checked={allShown} disabled={busy || loading || !visible.length} onChange={()=>setSelected(current=>allShown?current.filter(f=>!visible.some(m=>m.file===f)):[...new Set([...current,...visible.map(m=>m.file)])])}/></th>}<th scope="col">File name / Migration ID</th><th scope="col">Topic / Version group</th><th scope="col">Step</th><th scope="col">Rollback</th><th scope="col">Modified</th><th scope="col">Actions</th></tr></thead>
      <tbody>{!loading && !listError && visible.map(item => <tr key={item.file} data-selected={selected.includes(item.file)}>
        {canEdit && <td><input type="checkbox" aria-label={`Select ${item.file}`} disabled={busy} checked={selected.includes(item.file)} onChange={e=>setSelected(current=>e.target.checked?[...current,item.file]:current.filter(f=>f!==item.file))}/></td>}
        <td className="migration-filename"><span>{item.file}</span><small className="migration-cell-detail">ID <code>{item.version}</code></small></td>
        <td className="migration-group">{item.topic || <span className="hint">Ungrouped</span>}<small className="migration-cell-detail">{item.releaseVersion || 'No version group'}</small></td>
        <td><span className="migration-step">{item.step ?? 0}</span></td>
        <td><span className={`migration-rollback ${item.hasDown?'has-down':''}`}>{item.hasDown ? 'Includes Down script' : 'No Down script'}</span></td>
        <td className="migration-modified"><time dateTime={item.modifiedAt}>{new Date(item.modifiedAt).toLocaleDateString()}<small className="migration-cell-detail">{new Date(item.modifiedAt).toLocaleTimeString([], {hour:'2-digit',minute:'2-digit'})}</small></time></td>
        <td><div className="migration-actions">
          <button className="btn nav-button" disabled={busy} onClick={() => onOpen(item.file, 'view')}>View</button>
          <button className="btn nav-button" disabled={busy || !canEdit} onClick={() => onOpen(item.file, 'edit')}>Edit</button>
          <button className="btn nav-button migration-delete" disabled={busy || !canEdit} onClick={() => onOpen(item.file, 'delete')}>Delete</button>
        </div></td>
      </tr>)}
      {(loading || listError || !visible.length) && <tr><td colSpan={canEdit?7:6} className="migration-empty hint">{loading ? 'Loading migrations…' : listError ? 'Migration list unavailable.' : totalCount ? 'No migrations match your search.' : 'No migrations saved yet. Create a migration to get started.'}</td></tr>}
      </tbody>
    </table>
  </div>
}
