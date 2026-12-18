import type { ConstraintNameMismatch, SchemaObject } from '../../api'
import { schemaObjectTypes } from '../../schemaObjectTypes'

export type ObjectStatus = SchemaObject['status']
// What the update script does to the destination for an object, as Visual
// Studio's Schema Compare shows it. Skip = ticked off (or drops disabled).
export type ObjectAction = 'Add' | 'Change' | 'Delete' | 'Adjust' | 'Skip' | 'None'
export type GroupBy = 'type' | 'action' | 'schema' | 'none'
export type ObjectGroup = { id:string, label:string, objects:SchemaObject[] }

export const statusLabel: Record<ObjectStatus, string> = { Identical:'Identical', Different:'Different', SourceOnly:'Source only', DestinationOnly:'Destination only' }
export const statusOrder: ObjectStatus[] = ['SourceOnly', 'Different', 'DestinationOnly', 'Identical']
export const actionLabel: Record<ObjectAction, string> = { Add:'Add', Change:'Change', Delete:'Delete', Adjust:'Adjust', Skip:'Skip', None:'No action' }
const actionOrder: ObjectAction[] = ['Add', 'Change', 'Delete', 'Adjust', 'Skip', 'None']
export const maxConstraintNameLength = 128

export function isScriptable(item: SchemaObject, includeDrops: boolean) {
  return item.canGenerateUpdate || !!item.renameMismatches?.length || !!item.columnOrderMismatch?.canReorder || (includeDrops && item.status === 'DestinationOnly')
}

export function actionFor(item: SchemaObject, included: boolean, includeDrops: boolean): ObjectAction {
  if (!isScriptable(item, includeDrops)) return item.status === 'DestinationOnly' ? 'Skip' : 'None'
  if (!included) return 'Skip'
  return item.status === 'SourceOnly' ? 'Add' : item.status === 'DestinationOnly' ? 'Delete' : item.status === 'Different' ? 'Change' : 'Adjust'
}

export function filterObjects(objects: SchemaObject[], shown: Record<ObjectStatus, boolean>, search: string) {
  const needle = search.trim().toLowerCase()
  return objects.filter(item => shown[item.status] && (!needle || `${item.schema}.${item.name}`.toLowerCase().includes(needle) || item.type.toLowerCase().includes(needle)))
}

const typeIndex = (type: string) => { const index = schemaObjectTypes.findIndex(([value]) => value === type); return index < 0 ? schemaObjectTypes.length : index }
const typeLabel = (type: string) => schemaObjectTypes.find(([value]) => value === type)?.[1] || type

export function groupObjects(objects: SchemaObject[], groupBy: GroupBy, included: ReadonlySet<string>, includeDrops: boolean): ObjectGroup[] {
  const byName = (left: SchemaObject, right: SchemaObject) => typeIndex(left.type) - typeIndex(right.type) || `${left.schema}.${left.name}`.localeCompare(`${right.schema}.${right.name}`)
  if (groupBy === 'none') return objects.length ? [{ id:'', label:'', objects:[...objects].sort(byName) }] : []
  const groups = new Map<string, SchemaObject[]>()
  for (const item of objects) {
    const id = groupBy === 'type' ? item.type : groupBy === 'schema' ? item.schema : actionFor(item, included.has(item.key), includeDrops)
    groups.set(id, [...(groups.get(id) || []), item])
  }
  const rank = (id: string) => groupBy === 'type' ? typeIndex(id) : groupBy === 'action' ? actionOrder.indexOf(id as ObjectAction) : 0
  return [...groups.entries()]
    .sort(([left], [right]) => rank(left) - rank(right) || left.localeCompare(right))
    .map(([id, items]) => ({ id, label:groupBy === 'type' ? typeLabel(id) : groupBy === 'action' ? actionLabel[id as ObjectAction] : id, objects:groupBy === 'type' ? items : [...items].sort(byName) }))
}

export function summarizeSelection(objects: SchemaObject[], selectedKeys: readonly string[], includeDrops: boolean) {
  const summary: Record<ObjectAction, number> = { Add:0, Change:0, Delete:0, Adjust:0, Skip:0, None:0 }
  const selected = new Set(selectedKeys)
  for (const item of objects) if (selected.has(item.key) && isScriptable(item, includeDrops)) summary[actionFor(item, true, includeDrops)]++
  return summary
}

export const renameKey = (object: SchemaObject, mismatch: ConstraintNameMismatch) => `${object.key}|${mismatch.sourceName}|${mismatch.destinationName}`

// Every constraint pair worth renaming on a table. Older responses only carry
// the pairs that are not ignored yet, so fall back to those.
export function renameCandidates(object: SchemaObject): ConstraintNameMismatch[] {
  return object.renameMismatches?.length ? object.renameMismatches : object.nameMismatches ?? []
}

export function validateConstraintName(name: string) {
  if (!name.trim()) return 'Enter a name.'
  if (name.length > maxConstraintNameLength) return `Names are limited to ${maxConstraintNameLength} characters.`
  if (/[\u0000-\u001f]/.test(name)) return 'Names cannot contain control characters.'
  return ''
}

// Names that two constraints of one table would end up sharing.
export function duplicateNames(names: string[]) {
  const seen = new Map<string, number>()
  for (const name of names) seen.set(name.trim().toLowerCase(), (seen.get(name.trim().toLowerCase()) || 0) + 1)
  return new Set([...seen].filter(([, count]) => count > 1).map(([name]) => name))
}

// Columns that sit at a different position on the two sides.
export function movedColumns(source: string[], destination: string[]) {
  const position = new Map(destination.map((name, index) => [name.toLowerCase(), index]))
  return new Set(source.filter((name, index) => position.get(name.toLowerCase()) !== index).map(name => name.toLowerCase()))
}

export function plural(count: number, noun: string, pluralNoun = `${noun}s`) { return `${count} ${count === 1 ? noun : pluralNoun}` }
