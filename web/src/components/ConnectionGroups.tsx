import { Fragment, type ReactNode } from 'react'
import type { Target } from '../api'
import { useAccountPreference } from '../useAccountPreference'

const serverOf=(target:Target)=>target.connectionContext?.server?.trim().toLowerCase() || ''

// A friendly name typed on one connection also names every unnamed connection on the same server, so a server is named once.
export function serverAliases(targets:Target[]) {
  const aliases=new Map<string,string>()
  for(const target of [...targets].sort((a,b)=>a.name.localeCompare(b.name))) {
    const server=serverOf(target),alias=target.connectionContext?.serverAlias?.trim()
    if(server && alias && !aliases.has(server)) aliases.set(server,alias)
  }
  return aliases
}

export const serverAliasOf=(target:Target,aliases:Map<string,string>)=>target.connectionContext?.serverAlias?.trim() || aliases.get(serverOf(target)) || ''

// Groups share a friendly name when one is set, whichever servers carry it, and otherwise the server itself.
export function groupConnections(targets:Target[],grouped:boolean) {
  const aliases=serverAliases(targets)
  const groups=new Map<string,{name:string,items:Target[]}>()
  for(const target of [...targets].sort((a,b)=>a.name.localeCompare(b.name))) {
    const name=grouped ? serverAliasOf(target,aliases) || serverOf(target) || 'Unknown server' : ''
    const group=groups.get(name.toLowerCase())
    if(group) group.items.push(target)
    else groups.set(name.toLowerCase(),{name,items:[target]})
  }
  return [...groups.values()].map(({name,items})=>[name,items] as [string,Target[]]).sort(([a],[b])=>a.localeCompare(b))
}

export function useConnectionGrouping() {
  return useAccountPreference<boolean>('group-connections-by-server',false,value=>value===true)
}

export function GroupingToggle({value,onChange,ready,error}:{value:boolean,onChange:(value:boolean)=>void,ready:boolean,error?:string}) {
  return <><label className="schema-toggle"><input type="checkbox" checked={value} disabled={!ready} onChange={e=>onChange(e.target.checked)}/>Group by server</label>{error && <p role="alert">{error}</p>}</>
}

export default function ConnectionGroups({targets,grouped,children}:{targets:Target[],grouped:boolean,children:(target:Target)=>ReactNode}) {
  return <>{groupConnections(targets,grouped).map(([server,items])=>server
    ? <details className="connection-server-group" key={server} open><summary>{server} ({items.length})</summary>{items.map(target=><Fragment key={target.id}>{children(target)}</Fragment>)}</details>
    : <Fragment key="flat">{items.map(target=><Fragment key={target.id}>{children(target)}</Fragment>)}</Fragment>)}</>
}
