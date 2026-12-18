import { useRef, type KeyboardEvent } from 'react'
import type { SchemaObject } from '../../api'
import { actionFor, actionLabel, isScriptable, statusLabel, type GroupBy, type ObjectGroup } from './model'
import { Icon, TriCheckbox, TypeGlyph } from './primitives'

type Props = {
  groups: ObjectGroup[]
  groupBy: GroupBy
  selectedKey: string
  included: ReadonlySet<string>
  collapsed: ReadonlySet<string>
  includeDrops: boolean
  disabled: boolean
  onSelect: (key: string) => void
  onInclude: (key: string, checked: boolean) => void
  onIncludeGroup: (items: SchemaObject[], checked: boolean) => void
  onIncludeAll: (checked: boolean) => void
  onToggleCollapse: (id: string) => void
}

const actionHint: Partial<Record<string, string>> = {
  Add:'Created on the destination from the source definition',
  Change:'Altered on the destination to match the source',
  Delete:'Dropped from the destination',
  Adjust:'Only constraint names or column order are adjusted',
  Skip:'Not part of the script',
}

/** Visual Studio style results grid: tri-state checkboxes, grouped rows, a Difference and an Action column. */
export default function ResultsGrid({ groups, groupBy, selectedKey, included, collapsed, includeDrops, disabled, onSelect, onInclude, onIncludeGroup, onIncludeAll, onToggleCollapse }: Props) {
  const grid = useRef<HTMLDivElement>(null)
  const everything = groups.flatMap(group => group.objects)
  const scriptable = everything.filter(item => isScriptable(item, includeDrops))
  const includedCount = scriptable.filter(item => included.has(item.key)).length
  const reachable = groups.filter(group => !collapsed.has(group.id)).flatMap(group => group.objects)

  function move(event: KeyboardEvent<HTMLDivElement>) {
    if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key) || !reachable.length) return
    const current = reachable.findIndex(item => item.key === selectedKey)
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? reachable.length - 1
      : Math.min(reachable.length - 1, Math.max(0, current + (event.key === 'ArrowDown' ? 1 : -1)))
    event.preventDefault()
    onSelect(reachable[next].key)
    requestAnimationFrame(() => {
      const rows = Array.from(grid.current?.querySelectorAll('.schema-object') ?? []) as HTMLElement[]
      rows.find(row => row.dataset.key === reachable[next].key)?.querySelector<HTMLElement>('.schema-object-main')?.focus()
    })
  }

  return <div ref={grid} className="schema-grid" role="table" aria-label="Schema objects" aria-rowcount={everything.length} onKeyDown={move}>
    <div className="schema-grid-head" role="row">
      <span role="columnheader" className="col-check"><TriCheckbox checked={scriptable.length > 0 && includedCount === scriptable.length} indeterminate={includedCount > 0 && includedCount < scriptable.length}
        disabled={disabled || !scriptable.length} aria-label="Include all objects in script" onChange={onIncludeAll} /></span>
      <span role="columnheader">Name</span><span role="columnheader" className="col-type">Type</span><span role="columnheader">Difference</span><span role="columnheader">Action</span>
    </div>
    <div className="schema-grid-body">
      {groups.map(group => {
        const open = !collapsed.has(group.id)
        const groupScriptable = group.objects.filter(item => isScriptable(item, includeDrops))
        const groupIncluded = groupScriptable.filter(item => included.has(item.key)).length
        return <div className="schema-object-group" role="rowgroup" key={group.id} aria-label={group.label || undefined}>
          {groupBy !== 'none' && <div className="schema-object-group-heading" role="row">
            <span role="cell" className="col-check"><TriCheckbox checked={groupScriptable.length > 0 && groupIncluded === groupScriptable.length} indeterminate={groupIncluded > 0 && groupIncluded < groupScriptable.length}
              disabled={disabled || !groupScriptable.length} aria-label={`Include ${group.label} in script`} onChange={checked => onIncludeGroup(group.objects, checked)} /></span>
            <button type="button" className="schema-group-toggle" aria-expanded={open} aria-label={`${open ? 'Collapse' : 'Expand'} ${group.label}`} onClick={() => onToggleCollapse(group.id)}>
              <Icon name={open ? 'chevronDown' : 'chevronRight'} size={14} /><strong>{group.label}</strong><span>({group.objects.length})</span>
            </button>
          </div>}
          {open && group.objects.map(item => {
            const action = actionFor(item, included.has(item.key), includeDrops)
            const scriptableItem = isScriptable(item, includeDrops)
            return <div key={item.key} data-key={item.key} role="row" aria-selected={selectedKey === item.key}
              className={`schema-object status-${item.status} ${selectedKey === item.key ? 'active' : ''} ${groupBy === 'none' ? '' : 'nested'}`} onClick={() => onSelect(item.key)}>
              <span role="cell" className="col-check" onClick={event => event.stopPropagation()}>
                <TriCheckbox checked={included.has(item.key)} disabled={disabled || !scriptableItem} aria-label={`Include ${item.schema}.${item.name} in script`} onChange={checked => onInclude(item.key, checked)} />
              </span>
              <span role="cell" className="col-name"><button type="button" className="schema-object-main" onClick={() => onSelect(item.key)}>
                <TypeGlyph type={item.type} /><span className="schema-object-name">{item.schema}.{item.name}</span>
              </button></span>
              <span role="cell" className="schema-object-type col-type">{item.type}</span>
              <span role="cell"><span className={`schema-status ${item.status}`}><i aria-hidden="true" />{statusLabel[item.status]}</span></span>
              <span role="cell" className={`schema-action action-${action}`} title={actionHint[action] ?? (item.status === 'DestinationOnly' ? 'Turn on Include destructive drops to delete it from the destination' : undefined)}>{action === 'None' ? '—' : actionLabel[action]}</span>
            </div>
          })}
        </div>
      })}
    </div>
  </div>
}
