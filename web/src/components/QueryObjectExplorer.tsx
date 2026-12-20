import { useCallback, useEffect, useRef, useState, type MouseEvent } from 'react'
import type { DatabaseRelationship, DatabaseColumn, DatabaseObject, DatabaseParameter } from '../api'
import type { QueryMetadata } from './QueryEditor'
import { objectKey, qualifiedName, quoteIdentifier } from '../sql/completion'
import { hasColumns, isFunction, newObjectLabel, newObjectScript, objectActionGroups, objectLabels, objectScript, objectTypes, relationshipGroups, relationshipQuery, type ObjectAction } from '../sql/explorer'
import { errorMessage } from '../errors'
import ContextMenu, { type ContextMenuItem, type ContextMenuState } from './ContextMenu'
import ExplorerIcon, { type IconName } from './ExplorerIcon'

const typeIcon:Record<DatabaseObject['type'], IconName> = {
  table:'table', view:'view', procedure:'procedure', scalarFunction:'function', tableFunction:'function',
  userDefinedType:'type', tableType:'type', synonym:'synonym',
}
// PostgreSQL set-returning functions expose their input and output parameters.
const showsParameters = (object:DatabaseObject) => object.type === 'procedure' || object.type === 'scalarFunction' || (object.type === 'tableFunction' && object.engine === 'postgresql')
const catalogDetail = (object:DatabaseObject) => object.type === 'synonym'
  ? `For ${object.baseObjectName ?? 'an unknown object'}`
  : `${object.baseType ?? 'Unknown base type'} · ${object.isNullable ? 'nullable' : 'not null'}`

// What the user has opened in the tree. The page keeps one per connection so the tree comes back as it
// was left after browsing another connection or refreshing the metadata.
export type ObjectTreeState = { groups:Record<string, boolean>, expanded:string }

type Props = { metadata:QueryMetadata, onInsert:(sql:string) => void, onOpenScript:(sql:string) => void, embedded?:boolean, initialTree?:ObjectTreeState, onTreeChange?:(tree:ObjectTreeState) => void }

// The inline tree under a connection starts with every group closed; the Objects tab starts open.
export default function QueryObjectExplorer({ metadata, onInsert, onOpenScript, embedded = false, initialTree, onTreeChange }:Props) {
  const [filter, setFilter] = useState('')
  const [tree, setTree] = useState<ObjectTreeState>(() => initialTree ?? { groups:{}, expanded:'' })
  const [columns, setColumns] = useState<Record<string, DatabaseColumn[]>>({})
  const [parameters, setParameters] = useState<Record<string, DatabaseParameter[]>>({})
  const [loading, setLoading] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [menu, setMenu] = useState<ContextMenuState>()
  const [scripting, setScripting] = useState('')
  const [scriptError, setScriptError] = useState('')
  const [notice, setNotice] = useState('')
  const menuTrigger = useRef<HTMLElement | null>(null)

  useEffect(() => {
    if (!notice) return
    const timer = setTimeout(() => setNotice(''), 3000)
    return () => clearTimeout(timer)
  }, [notice])

  const closeMenu = useCallback((restoreFocus = false) => {
    setMenu(undefined)
    if (restoreFocus) menuTrigger.current?.focus()
  }, [])
  // The contextmenu event from the keyboard (Menu key, Shift+F10) and a click on the actions button
  // carry no pointer position, so the menu opens beside the trigger instead.
  function openMenu(event:MouseEvent<HTMLElement>, label:string, items:ContextMenuItem[], trigger:HTMLElement | null) {
    event.preventDefault()
    const box = (trigger ?? event.currentTarget).getBoundingClientRect(), positioned = event.clientX !== 0 || event.clientY !== 0
    menuTrigger.current = trigger
    setMenu({ x:positioned ? event.clientX : box.left, y:positioned ? event.clientY : box.bottom, label, items, anchor:trigger ?? event.currentTarget })
  }

  // Scripts open in a new SQL tab for review; nothing runs until the user runs it.
  async function runAction(object:DatabaseObject, action:ObjectAction) {
    setScriptError(''); setNotice('')
    const name = `${object.schema}.${object.name}`
    if (action === 'copyName') {
      try { await navigator.clipboard.writeText(qualifiedName(object)); setNotice(`Copied ${qualifiedName(object)}.`) }
      catch { setScriptError(`Could not copy ${name} to the clipboard.`) }
      return
    }
    setScripting(name)
    try { onOpenScript(await objectScript(object, action, metadata)) }
    catch (e) { setScriptError(errorMessage(e, `Could not script ${name}.`)) }
    finally { setScripting(current => current === name ? '' : current) }
  }
  const objectItems = (object:DatabaseObject):ContextMenuItem[] => objectActionGroups(object).flatMap((group, groupIndex) =>
    group.map(({ action, label }, index) => ({ label, onSelect:() => void runAction(object, action), separatorBefore:groupIndex > 0 && index === 0 })))
  const groupItems = (type:DatabaseObject['type']):ContextMenuItem[] => [{ label:newObjectLabel(type), onSelect:() => { setScriptError(''); onOpenScript(newObjectScript(type, metadata.engine)) } }]

  function changeTree(patch:Partial<ObjectTreeState>) {
    const next = { ...tree, ...patch }
    setTree(next)
    onTreeChange?.(next)
  }
  const groupOpen = (type:string) => tree.groups[type] ?? !embedded
  const toggleGroup = (type:string) => changeTree({ groups:{ ...tree.groups, [type]:!groupOpen(type) } })

  // An object restored as open has no columns or parameters yet, because the metadata was loaded again.
  useEffect(() => {
    const restored = metadata.objects.find(object => objectKey(object) === tree.expanded)
    if (restored) void load(restored)
  }, [])

  async function expand(object:DatabaseObject) {
    const key = objectKey(object)
    changeTree({ expanded:tree.expanded === key ? '' : key })
    await load(object)
  }

  async function load(object:DatabaseObject) {
    const key = objectKey(object)
    const parameterised = showsParameters(object)
    if (!parameterised && !hasColumns(object)) return
    if (parameterised ? parameters[key] : columns[key]) return
    setLoading(key); setErrors(current => ({ ...current, [key]:'' }))
    try {
      if (parameterised) { const result = await metadata.loadParameters(object); setParameters(current => ({ ...current, [key]:result })) }
      else { const result = await metadata.loadColumns(object); setColumns(current => ({ ...current, [key]:result })) }
    } catch (e) { setErrors(current => ({ ...current, [key]:errorMessage(e, `Could not load ${parameterised ? 'parameters' : 'columns'}.`) })) }
    finally { setLoading(current => current === key ? '' : current) }
  }

  const objects = metadata.objects.filter(object => `${object.schema}.${object.name}`.toLocaleLowerCase().includes(filter.toLocaleLowerCase()))
  const groups = objectTypes.map(type => ({ type, items:objects.filter(object => object.type === type) })).filter(group => group.items.length)

  return <>
    {!embedded && <input className="input query-object-filter" type="search" aria-label="Filter database objects" placeholder="Filter database objects…" value={filter} onChange={e => setFilter(e.target.value)} />}
    <div className={`query-object-list${embedded ? ' query-object-list-embedded' : ''}`}>
      {!embedded && <Relationships metadata={metadata} filter={filter} onOpenScript={onOpenScript} />}
      {scripting && <p className="query-sidebar-hint" role="status">Scripting {scripting}…</p>}
      {notice && <p className="query-sidebar-hint" role="status">{notice}</p>}
      {scriptError && <p className="error-message" role="alert">{scriptError}</p>}
      {!groups.length && <p className="query-sidebar-hint">{filter ? 'No matching objects.' : 'No visible database objects.'}</p>}
      {groups.map(group => {
        const groupExpanded = groupOpen(group.type)
        return <div key={group.type} className="query-object-group">
          <button type="button" className="query-object-group-header" aria-expanded={groupExpanded} onClick={() => toggleGroup(group.type)}
            onContextMenu={event => openMenu(event, `${objectLabels[group.type]} actions`, groupItems(group.type), event.currentTarget)}>
            <ExplorerIcon name="chevron" expanded={groupExpanded} />
            <ExplorerIcon name="folder" />
            <span>{objectLabels[group.type]}</span>
            <span className="query-object-group-count">{group.items.length}</span>
          </button>
          {groupExpanded && group.items.map(object => {
            const key = objectKey(object), open = tree.expanded === key, parameterised = showsParameters(object), detailed = parameterised || hasColumns(object)
            const noun = parameterised ? 'parameters' : detailed ? 'columns' : 'details'
            return <div key={key} className="query-object">
              <div className="query-object-heading" onContextMenu={event => openMenu(event, `${object.schema}.${object.name} actions`, objectItems(object), event.currentTarget.querySelector<HTMLElement>('.query-object-toggle'))}>
                <button type="button" className="query-object-toggle" aria-expanded={open} onClick={() => void expand(object)} title={`Show ${noun} for ${object.schema}.${object.name}`}><ExplorerIcon name="chevron" expanded={open} /><ExplorerIcon name={typeIcon[object.type]} /><span>{object.schema}.{object.name}</span></button>
                <button type="button" className="query-object-insert" title={`Insert ${object.schema}.${object.name}`} aria-label={`Insert ${object.schema}.${object.name}`} onClick={() => onInsert(isFunction(object) ? `${qualifiedName(object)}()` : qualifiedName(object))}>+</button>
                <button type="button" className="query-object-insert query-object-actions" aria-haspopup="menu" title={`Actions for ${object.schema}.${object.name}`} aria-label={`Actions for ${object.schema}.${object.name}`}
                  onClick={event => openMenu(event, `${object.schema}.${object.name} actions`, objectItems(object), event.currentTarget)}>⋯</button>
              </div>
              {open && <div className="query-object-columns">
                {loading === key && <p className="query-sidebar-hint">Loading {noun}…</p>}
                {errors[key] && <p className="error-message">{errors[key]}</p>}
                {!detailed
                  ? <p className="query-sidebar-hint">{catalogDetail(object)}</p>
                  : parameterised
                  ? (parameters[key]?.length
                      ? parameters[key].map(parameter => <span key={parameter.ordinal} className="query-object-parameter"><span>{parameter.name ?? `@${parameter.ordinal}`}</span><small>{parameter.type}{parameter.isInputOutput ? ' · in/out' : parameter.isOutput ? ' · out' : ''}</small></span>)
                      : (loading !== key && !errors[key] && <p className="query-sidebar-hint">No parameters.</p>))
                  : columns[key]?.map(column => <button type="button" key={column.ordinal} title={`Insert ${column.name} (${column.type}${column.isNullable ? ', nullable' : ''})`} onClick={() => onInsert(quoteIdentifier(column.name, object.engine))}><span>{column.name}</span><small>{column.type}</small></button>)}
              </div>}
            </div>
          })}
        </div>
      })}
    </div>
    {menu && <ContextMenu menu={menu} onClose={closeMenu} />}
  </>
}

function Relationships({metadata, filter, onOpenScript}:Pick<Props,'metadata'|'onOpenScript'> & {filter:string}) {
  const [expanded, setExpanded] = useState(false)
  const [keys, setKeys] = useState<DatabaseRelationship[][]>()
  const [error, setError] = useState('')

  useEffect(() => {
    if (!expanded || keys) return
    let active = true
    setError('')
    metadata.loadRelationships().then(rows => {
      if (active) setKeys(relationshipGroups(rows))
    }).catch(e => { if (active) setError(errorMessage(e, 'Could not load relationships.')) })
    return () => { active = false }
  }, [expanded, metadata, keys])

  const visible = keys?.filter(([row]) => [row.foreignKeyName, `${row.fromSchema}.${row.fromTable}`, `${row.toSchema}.${row.toTable}`]
    .some(field => field.toLocaleLowerCase().includes(filter.toLocaleLowerCase())))
  return <div className="query-object-group">
    <button type="button" className="query-object-group-header" aria-expanded={expanded} onClick={() => setExpanded(value => !value)}>
      <ExplorerIcon name="chevron" expanded={expanded}/><ExplorerIcon name="folder"/>Foreign keys
      {visible && <span className="query-object-group-count">{visible.length}</span>}
    </button>
    {expanded && <div className="query-object-columns">
      {error ? <p role="alert">{error}</p> : !visible ? <p role="status">Loading relationships…</p>
        : !visible.length ? <p className="query-sidebar-hint">No matching foreign keys.</p>
        : visible.map((key, index) => {
          const row = key[0]
          const label = `${row.fromSchema}.${row.fromTable} → ${row.toSchema}.${row.toTable}`
          return <button key={index} type="button" title={`Open JOIN for ${row.foreignKeyName} in a new tab`}
              onClick={() => onOpenScript(relationshipQuery(key, metadata.engine))}>
            <span>{label}</span>
            <small>{row.foreignKeyName}{row.isDisabled ? ' · disabled' : ''} · {key.map(pair => `${pair.fromColumn} → ${pair.toColumn}`).join(', ')}</small>
          </button>
        })}
    </div>}
  </div>
}
