import { useEffect, useId, useRef, useState } from 'react'
import { discoverDatabases, type DatabaseDiscovery } from '../api'
import { buildConnectionString, DEFAULT_CONNECTION_FIELDS, type ConnectionFields, type DatabaseEngine } from '../connections'
import { errorMessage } from '../errors'

interface Props {
  engine?: DatabaseEngine
  value: string
  onChange: (value: string, defaultName?:string) => void
  label?: string
  placeholder?: string
  required?: boolean
  disabled?: boolean
  hint?: string
  serverFirst?: boolean
  canDiscover?: boolean
}

export default function ConnectionStringEditor({engine='sqlserver',value,onChange,label='Connection string',placeholder='Server=…;Database=…;…',required=false,disabled=false,hint,serverFirst=false,canDiscover=false}:Props) {
  const native = engine !== 'sqlserver'
  const defaultPort = engine === 'postgresql' ? 5432 : 3306
  const defaults = {...DEFAULT_CONNECTION_FIELDS,engine}
  const hintId = useId()
  const [expanded,setExpanded]=useState(serverFirst)
  const [fields,setFields]=useState<ConnectionFields>(defaults)
  const [error,setError]=useState('')
  const [discovery,setDiscovery]=useState<DatabaseDiscovery>()
  const [discovering,setDiscovering]=useState(false)
  const request = useRef<AbortController>()
  const pasted = useRef('')
  function clearBuilder(){setExpanded(false);setFields(defaults);setError('')}
  useEffect(()=>{if(!value && !serverFirst)clearBuilder()},[value,serverFirst])
  useEffect(()=>()=>request.current?.abort(),[])

  function resetDiscovery() {
    request.current?.abort()
    request.current = undefined
    setDiscovering(false)
    setDiscovery(undefined)
  }
  function useServerDetails(next:ConnectionFields) {
    try { onChange(buildConnectionString(next,true),next.database.trim() || next.server.trim()) }
    catch { onChange('') }
  }
  function change(next:ConnectionFields, catalogChanged = true) {
    setFields(next);setError('')
    if (catalogChanged) resetDiscovery()
    if (serverFirst) useServerDetails(next)
  }
  function toggle() {
    if (!serverFirst) { if (expanded) clearBuilder(); else setExpanded(true); return }
    resetDiscovery();setError('')
    if (expanded) onChange(pasted.current)
    else { pasted.current = value; useServerDetails(fields) }
    setExpanded(!expanded)
  }
  function apply(){
    try {onChange(buildConnectionString(fields,native));clearBuilder()}
    catch(exception){setError(errorMessage(exception, 'Check the connection details.'))}
  }
  async function discover() {
    resetDiscovery();setError('')
    let connectionString:string
    try { connectionString = buildConnectionString(fields,true) }
    catch (exception) { setError(errorMessage(exception,'Check the connection details.')); return }
    const controller = new AbortController()
    request.current = controller
    setDiscovering(true)
    try {
      const result = await discoverDatabases(connectionString,controller.signal,engine)
      if (request.current === controller) setDiscovery(result)
    } catch (exception) {
      if (request.current === controller) setError(errorMessage(exception,'Could not discover databases.'))
    } finally {
      if (request.current === controller) { request.current = undefined; setDiscovering(false) }
    }
  }

  const entra = fields.authentication === 'entra-service-principal'
  return <div className={`connection-string-editor${expanded ? ' connection-string-editor-expanded' : ''}`}>
    {(!serverFirst || !expanded) && <>
      <label>{label}<input className="input" type="password" autoComplete="new-password" required={required} disabled={disabled} aria-describedby={hint ? hintId : undefined}
        value={value} placeholder={placeholder} onChange={event=>{if(!serverFirst)clearBuilder();onChange(event.target.value)}}/></label>
      {hint && <p className="hint connection-string-hint" id={hintId}>{hint}</p>}
    </>}
    <button className="link-button connection-builder-toggle" type="button" disabled={disabled} aria-expanded={serverFirst ? undefined : expanded}
      onClick={toggle}>{serverFirst ? expanded ? 'Use a connection string' : 'Enter server details' : 'Build from connection details'}</button>
    {expanded && <fieldset className="connection-builder" disabled={disabled}>
      <legend>{serverFirst ? 'Server details' : 'New connection details'}</legend>
      {!serverFirst && <p className="hint">These fields create a new connection string when you choose Use connection details.{!native && ' Keep a pasted string to retain additional driver options.'}</p>}
      <div className="connection-form">
        <label>Server<input className="input" value={fields.server} placeholder={native ? 'db.example.com' : 'server,1433 or server\\instance'} onChange={event=>change({...fields,server:event.target.value})}/></label>
        {native && <label>Port<input className="input" type="number" min={1} max={65535} value={fields.port === undefined ? defaultPort : Number.isFinite(fields.port) ? fields.port : ''} onChange={event=>change({...fields,port:event.target.valueAsNumber})}/></label>}
        <label>Database<input className="input" value={fields.database} placeholder={native ? engine === 'postgresql' ? 'postgres' : 'No default database' : serverFirst ? 'Login default' : undefined} onChange={event=>change({...fields,database:event.target.value})}/></label>
        {!native && <label>Authentication mode<select className="select" value={fields.authentication} onChange={event=>change({...fields,authentication:event.target.value as ConnectionFields['authentication'],username:'',password:''})}>
          <option value="sql">SQL Server login</option><option value="windows">Application service account (Windows)</option>
          <option value="entra-service-principal">Microsoft Entra service principal</option>
        </select></label>}
        {fields.authentication==='windows' ? <p className="hint">SQL Server receives the application's Windows service identity.</p> : <>
          <label>{entra ? 'Application client ID' : native ? 'Username' : 'SQL login'}<input className="input" autoComplete="off" value={fields.username} onChange={event=>change({...fields,username:event.target.value})}/></label>
          <label>{entra ? 'Client secret' : 'Password'}<input className="input" type="password" autoComplete="new-password" value={fields.password} onChange={event=>change({...fields,password:event.target.value})}/></label>
        </>}
        <label>Connection timeout (seconds)<input className="input" type="number" min={1} max={120} step={1} value={Number.isFinite(fields.connectTimeout) ? fields.connectTimeout : ''} onChange={event=>change({...fields,connectTimeout:event.target.valueAsNumber})}/></label>
      </div>
      <label className="schema-toggle"><input type="checkbox" disabled={entra} checked={entra || fields.encrypt} onChange={event=>change({...fields,encrypt:event.target.checked})}/>Encrypt SQL connection</label>
      <label className="schema-toggle"><input type="checkbox" disabled={entra || (native && !fields.encrypt)} checked={!entra && (!native || fields.encrypt) && fields.trustServerCertificate} onChange={event=>change({...fields,trustServerCertificate:event.target.checked})}/>Trust server certificate without validation</label>
      {!serverFirst && <button className="btn" type="button" onClick={apply}>Use connection details</button>}
      {serverFirst && canDiscover && <button className="btn nav-button" type="button" disabled={discovering || !value} onClick={discover}>{discovering ? 'Discovering…' : 'Discover databases'}</button>}
      {discovery && <div className="connection-discovery">
        <p role="status">{discovery.engine}{discovery.currentDatabaseOnly ? ' · Catalog limited to the connected database' : ''}</p>
        {discovery.databases.length > 0 ? <label>Discovered databases
          <select className="select" value={discovery.databases.some(database=>database.name===fields.database) ? fields.database : ''}
            onChange={event=>change({...fields,database:event.target.value},false)}>
            <option value="">Choose a database</option>
            {discovery.databases.map(database=><option key={database.name} value={database.name}>
              {[database.name,database.edition,database.serviceObjective,database.elasticPoolName].filter(Boolean).join(' · ')}
            </option>)}
          </select>
        </label> : <p className="hint">No user databases are visible to this login. You can enter a database name directly.</p>}
        {discovery.truncated && <p className="hint">The list shows the first 250 databases. Enter a database name directly to use another one.</p>}
      </div>}
      {error && <p role="alert">{error}</p>}
    </fieldset>}
  </div>
}
