import { forwardRef } from 'react'
import type { DatabaseObject } from '../api'
import { objectKey } from '../sql/completion'

type Props = { objects:DatabaseObject[] | undefined, choice:string, placeholder:string, onChange:(choice:string) => void }

const SourceTableSelect = forwardRef<HTMLSelectElement, Props>(function SourceTableSelect({ objects, choice, placeholder, onChange }, ref) {
  return <label className="insert-script-table">Table
    <select ref={ref} className="select" value={choice} disabled={!objects} onChange={e => onChange(e.target.value)}>
      <option value="">{objects ? placeholder : 'Loading tables…'}</option>
      {objects && (['table', 'view'] as const).map(type => <optgroup key={type} label={type === 'table' ? 'Tables' : 'Views'}>
        {objects.filter(item => item.type === type).map(item => <option key={objectKey(item)} value={objectKey(item)}>{item.schema}.{item.name}</option>)}
      </optgroup>)}
    </select>
  </label>
})
export default SourceTableSelect
