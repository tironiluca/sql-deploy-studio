import { engineNames, type DatabaseEngine } from '../connections'

type Props = {engine?:DatabaseEngine, disabled:boolean, onChange:(engine:DatabaseEngine)=>void}

export default function MigrationEngineCheck({engine='sqlserver', disabled, onChange}:Props) {
  return <>
    <label>Check script for <select className="select" value={engine} disabled={disabled}
      onChange={event=>onChange(event.target.value as DatabaseEngine)}>
      {Object.entries(engineNames).map(([key,name])=><option key={key} value={key}>{name}</option>)}
    </select></label>
    <p className="hint">{engine==='sqlserver'
      ? 'SQL Server accepts GO batch separators. Adapt for deployment can rewrite transaction handling and a leading USE. Review the result before saving.'
      : 'Check for deployment reviews transaction rules and keeps the original SQL. Omit GO and client commands such as DELIMITER.'}
      {engine==='mysql' && <> For MySQL DDL, add <code>-- +migrate Transaction External</code> above the Up marker.</>}
    </p>
  </>
}
