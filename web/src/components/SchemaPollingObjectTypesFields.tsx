import { schemaTypesFor } from '../schemaObjectTypes'
import type { DatabaseEngine } from '../connections'

type Props = { objectTypes:string[], onChange:(types:string[]) => void, engine?:DatabaseEngine }

export default function SchemaPollingObjectTypesFields({ objectTypes, onChange, engine }:Props) {
  const schemaObjectTypes = schemaTypesFor(engine)
  return <div className="schema-option-list">
    <label className="schema-toggle"><input type="checkbox" checked={schemaObjectTypes.every(([value]) => objectTypes.includes(value))} onChange={event => onChange(event.target.checked ? schemaObjectTypes.map(([value]) => value) : [])} /> Include all object types</label>
    {schemaObjectTypes.map(([value, text]) => <label className="schema-toggle" key={value}><input type="checkbox" checked={objectTypes.includes(value)} onChange={event => onChange(event.target.checked ? [...objectTypes, value] : objectTypes.filter(type => type !== value))} /> Include {text}</label>)}
  </div>
}
