import type { QueryParameter } from '../api'
import { useRef } from 'react'
import { parameterExample, parameterTypes } from '../sql/parameterTypes'

export default function QueryParameters({definitions, values, onDefinitions, onValues, disabled = false}:{
  definitions:QueryParameter[], values:Record<string,string|null>, onDefinitions:(definitions:QueryParameter[])=>void,
  onValues:(values:Record<string,string|null>)=>void, disabled?:boolean,
}) {
  const panel=useRef<HTMLDetailsElement>(null)
  function change(index:number, patch:Partial<QueryParameter>) {
    onDefinitions(definitions.map((definition,i)=>i === index ? {...definition,...patch} : definition))
    const next = {...values}; delete next[definitions[index].name]; onValues(next)
  }
  return <details className="query-parameters" ref={panel} onKeyDown={event=>{if(event.key==='Escape' && panel.current){panel.current.open=false;panel.current.querySelector('summary')?.focus();event.stopPropagation()}}}><summary>Query parameters ({definitions.length})</summary>
    <div className="query-parameter-panel">
      <p className="hint">Use @name for data and {'{{name}}'} for one identifier component, outside quotes. Values stay in this tab and are never saved. Keep secrets in credential profiles.</p>
      {definitions.map((definition,index)=>{const value=Object.prototype.hasOwnProperty.call(values,definition.name)?values[definition.name]:undefined;return <fieldset key={index} className="query-parameter-row" disabled={disabled}>
        <legend>Parameter {index+1}</legend>
        <label>Name<input className="input" aria-label={`Parameter ${index+1} name`} maxLength={128} value={definition.name} onChange={e=>change(index,{name:e.target.value})}/></label>
        <label>Type<select className="select" aria-label={`Parameter ${index+1} type`} value={definition.type} onChange={e=>change(index,{type:e.target.value})} disabled={definition.identifier}>{parameterTypes.map(type=><option key={type}>{type}</option>)}</select></label>
        <label><input type="checkbox" checked={definition.identifier} onChange={e=>change(index,{identifier:e.target.checked,...(e.target.checked ? {type:'NVarChar',required:true}:{})})}/>Identifier</label>
        <label><input type="checkbox" checked={definition.required} disabled={definition.identifier} onChange={e=>change(index,{required:e.target.checked})}/>Required</label>
        <label>Value<input className="input" aria-label={`Value for ${definition.name || `parameter ${index+1}`}`} maxLength={definition.identifier?128:4000} placeholder={parameterExample(definition.type)} disabled={value===null || (!definition.required && value===undefined)} value={value ?? ''} onChange={e=>onValues({...values,[definition.name]:e.target.value})}/></label>
        {!definition.required && !definition.identifier && <label><input type="checkbox" checked={value===null || value===undefined} onChange={e=>onValues({...values,[definition.name]:e.target.checked?null:''})}/>Use NULL</label>}
        <button className="btn nav-button" onClick={()=>{onDefinitions(definitions.filter((_,i)=>i!==index));const next={...values};delete next[definition.name];onValues(next)}} aria-label={`Remove parameter ${index+1}`}>Remove</button>
      </fieldset>})}
      <button className="btn nav-button" disabled={disabled || definitions.length>=100} onClick={()=>onDefinitions([...definitions,{name:'',type:'NVarChar',required:true,identifier:false}])}>Add query parameter</button>
    </div>
  </details>
}
