import type { DatabaseEngine } from './connections'

export const schemaObjectTypes = [
  ['Schema', 'Schemas'], ['Table', 'Tables'], ['View', 'Views'], ['StoredProcedure', 'Stored procedures'], ['Function', 'Functions'],
  ['Trigger', 'Triggers'], ['Sequence', 'Sequences'], ['Synonym', 'Synonyms'], ['UserDefinedType', 'Alias types'], ['TableType', 'Table types']
] as const

export function schemaTypesFor(engine: DatabaseEngine = 'sqlserver'): readonly (readonly [string, string])[] {
  if (engine === 'sqlserver') return schemaObjectTypes
  return schemaObjectTypes
    .filter(([type]) => ['Table', 'View', 'StoredProcedure', 'Function', 'Trigger'].includes(type)
      || (engine === 'postgresql' && ['Schema', 'UserDefinedType', 'Sequence'].includes(type)))
    .map(([type, text]) => [type, type === 'UserDefinedType' ? 'Enum types' : text] as const)
}
