import { useEffect, useId, useState } from 'react'
import { buildConnectionString, DEFAULT_CONNECTION_FIELDS, type ConnectionFields } from '../connections'
import { errorMessage } from '../errors'

interface Props {
  value: string
  onChange: (value: string) => void
  label?: string
  placeholder?: string
  required?: boolean
  disabled?: boolean
  hint?: string
}

export default function ConnectionStringEditor({value,onChange,label='Connection string',placeholder='Server=…;Database=…;…',required=false,disabled=false,hint}:Props) {
  const hintId = useId()
  const [expanded,setExpanded]=useState(false)
  const [fields,setFields]=useState<ConnectionFields>({...DEFAULT_CONNECTION_FIELDS})
  const [error,setError]=useState('')
  function clearBuilder(){setExpanded(false);setFields({...DEFAULT_CONNECTION_FIELDS});setError('')}
  useEffect(()=>{if(!value)clearBuilder()},[value])
  function change<K extends keyof ConnectionFields>(key:K,next:ConnectionFields[K]) {
    setFields(current=>({...current,[key]:next}));setError('')
  }
  function apply(){
    try {onChange(buildConnectionString(fields));clearBuilder()}
    catch(exception){setError(errorMessage(exception, 'Check the connection details.'))}
  }
  return <div className={`connection-string-editor${expanded ? ' connection-string-editor-expanded' : ''}`}>
    <label>{label}<input className="input" type="password" autoComplete="new-password" required={required} disabled={disabled} aria-describedby={hint ? hintId : undefined}
      value={value} placeholder={placeholder} onChange={event=>{clearBuilder();onChange(event.target.value)}}/></label>
    {hint && <p className="hint connection-string-hint" id={hintId}>{hint}</p>}
    <button className="link-button connection-builder-toggle" type="button" disabled={disabled} aria-expanded={expanded}
      onClick={()=>expanded ? clearBuilder() : setExpanded(true)}>Build from connection details</button>
    {expanded && <fieldset className="connection-builder" disabled={disabled}>
      <legend>New connection details</legend>
      <p className="hint">These fields create a new connection string when you choose Use connection details. Keep a pasted string to retain additional driver options.</p>
      <div className="connection-form">
        <label>Server<input className="input" value={fields.server} placeholder="server,1433 or server\instance" onChange={event=>change('server',event.target.value)}/></label>
        <label>Database<input className="input" value={fields.database} onChange={event=>change('database',event.target.value)}/></label>
        <label>Authentication mode<select className="select" value={fields.authentication} onChange={event=>setFields(current=>({...current,authentication:event.target.value as ConnectionFields['authentication'],username:'',password:''}))}>
          <option value="sql">SQL Server login</option><option value="windows">Application service account (Windows)</option>
        </select></label>
        {fields.authentication==='sql' ? <>
          <label>SQL login<input className="input" autoComplete="off" value={fields.username} onChange={event=>change('username',event.target.value)}/></label>
          <label>Password<input className="input" type="password" autoComplete="new-password" value={fields.password} onChange={event=>change('password',event.target.value)}/></label>
        </> : <p className="hint">SQL Server receives the application's Windows service identity. Signing in to SQL Deploy does not delegate your browser identity to SQL Server.</p>}
        <label>Connection timeout (seconds)<input className="input" type="number" min={1} max={120} step={1} value={Number.isFinite(fields.connectTimeout) ? fields.connectTimeout : ''} onChange={event=>change('connectTimeout',event.target.valueAsNumber)}/></label>
      </div>
      <label className="schema-toggle"><input type="checkbox" checked={fields.encrypt} onChange={event=>change('encrypt',event.target.checked)}/>Encrypt SQL connection</label>
      <label className="schema-toggle"><input type="checkbox" checked={fields.trustServerCertificate} onChange={event=>change('trustServerCertificate',event.target.checked)}/>Trust server certificate without validation</label>
      <button className="btn" type="button" onClick={apply}>Use connection details</button>
      {error && <p role="alert">{error}</p>}
    </fieldset>}
  </div>
}
