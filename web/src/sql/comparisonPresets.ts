import type { SchemaCompareOptions } from '../api'
import { schemaObjectTypes } from '../schemaObjectTypes'

export type ComparisonPreset = { id:string, name:string, objectTypes:string[], options:SchemaCompareOptions }
export function normalizeComparisonPresets(value:unknown):ComparisonPreset[] {
  if (!Array.isArray(value)) return []
  const ids = new Set<string>(), names = new Set<string>()
  return value.slice(0,25).filter((preset:any) => {
    if (!preset || typeof preset.id!=='string' || !preset.id || preset.id.length>100 || typeof preset.name!=='string' || !preset.name.trim() || preset.name.length>100
      || !Array.isArray(preset.objectTypes) || !preset.options || typeof preset.options!=='object'
      || typeof preset.options.defaultSchema!=='string' || preset.options.defaultSchema.length>128
      || optionKeys.some(key=>typeof preset.options[key]!=='boolean' && !(optionalKeys.includes(key) && preset.options[key]===undefined)) || ids.has(preset.id) || names.has(preset.name.trim().toLowerCase())) return false
    ids.add(preset.id);names.add(preset.name.trim().toLowerCase());return true
  }).map(preset=>({id:preset.id,name:preset.name.trim(),objectTypes:schemaObjectTypes.map(([type])=>type).filter(type=>preset.objectTypes.includes(type)),
    options:Object.fromEntries([['defaultSchema',preset.options.defaultSchema],...optionKeys.map(key=>[key,preset.options[key] ?? false])]) as SchemaCompareOptions}))
}
const optionKeys = ['ignoreCase','ignoreWhitespace','ignoreComments','ignoreIdentifierDelimiters','ignoreDefaultSchemaQualifiers','ignoreColumnCollation','ignoreIdentitySeed','ignoreIncrement','ignoreWithNocheckOnCheckConstraints','ignoreWithNocheckOnForeignKeys','ignoreCheckConstraintValueOrder','matchSourceColumnOrder','blockOnPossibleDataLoss'] as const
// Presets saved before an option existed do not carry it; it reads as off.
const optionalKeys:readonly string[] = ['ignoreCheckConstraintValueOrder','matchSourceColumnOrder','blockOnPossibleDataLoss']
