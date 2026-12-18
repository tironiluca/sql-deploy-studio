import { useState, type ReactNode } from 'react'
import type { QueryResult } from '../api'
import QueryResultsGrid from './QueryResultsGrid'

export default function QueryExecutionResults({ result, targetId, targetName, sql, footerAction }:{ result:QueryResult, targetId:string, targetName:string, sql:string, footerAction?:ReactNode }) {
  const [active, setActive] = useState(0)
  const sets = result.resultSets ?? [result]
  const current = sets[active] ?? sets[0]
  return <>
    {sets.length > 1 && <div className="query-result-tabs" role="group" aria-label="SQL result sets">
      {sets.map((set, index) => <button type="button" key={index} className={`query-result-tab${index === active ? ' active' : ''}`} aria-pressed={index === active} onClick={() => setActive(index)}>
        Result {index + 1}<span className="query-result-count">{set.rowCount.toLocaleString()}{set.truncated ? '+' : ''}</span>
      </button>)}
    </div>}
    {current ? <QueryResultsGrid key={active} result={current} targetId={targetId} targetName={targetName} sql={sql} footerAction={footerAction} />
      : <><div className="query-grid-empty" role="status">{result.error ? 'Script stopped with an error. See Messages for details.' : 'Script completed successfully.'}{result.recordsAffected != null && ` ${result.recordsAffected.toLocaleString()} rows affected.`} No result sets returned.</div>
        {footerAction && <div className="query-grid-footer query-outcome-footer">{footerAction}</div>}</>}
  </>
}
