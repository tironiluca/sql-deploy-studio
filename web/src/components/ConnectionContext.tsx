import type { CSSProperties } from 'react'
import type { ConnectionContext as Context } from '../api'

export function headerStyle(color?:string|null):CSSProperties|undefined {
  if (!color || !/^#[\da-f]{6}$/i.test(color)) return undefined
  const rgb=[1,3,5].map(i=>parseInt(color.slice(i,i+2),16)/255).map(v=>v<=0.04045?v/12.92:((v+0.055)/1.055)**2.4)
  const luminance=0.2126*rgb[0]+0.7152*rgb[1]+0.0722*rgb[2]
  return {backgroundColor:color,color:luminance>0.179?'#000000':'#FFFFFF'}
}

export function ConnectionLabel({name,context}:{name:string,context?:Context|null}) {
  return <span className="connection-context" style={headerStyle(context?.headerColor)}>{name}{context?.profileName && <> · {context.profileName}</>}{context?.server && <> · {context.server}</>}{context?.database && <> / {context.database}</>}</span>
}

export function HeaderColorPicker({value,onChange,disabled=false,previewName='Connection header preview'}:{value:string,onChange:(color:string)=>void,disabled?:boolean,previewName?:string}) {
  return <div className="header-color-picker">
    <div className="header-color-controls">
      <label>Header color<input type="color" value={value || '#336699'} disabled={disabled} onChange={e=>onChange(e.target.value)}/></label>
      <button className="btn nav-button" type="button" disabled={disabled || !value} onClick={()=>onChange('')}>Reset header color</button>
    </div>
    <div className="header-color-preview"><span className="hint">Preview</span><span className="header-color-preview-name" style={headerStyle(value)}>{previewName}</span></div>
  </div>
}
