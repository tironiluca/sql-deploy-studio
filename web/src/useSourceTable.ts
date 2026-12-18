import { useEffect, useState } from 'react'
import * as api from './api'
import { completionContext, objectKey } from './sql/completion'
import { errorMessage } from './errors'

// The connection the rows came from may differ from the suggestions database, so read its own
// catalog, look for the table in the query's FROM clause, and load that table's columns.
export function useSourceTable(targetId:string, sql:string) {
  const [objects, setObjects] = useState<api.DatabaseObject[]>()
  const [choice, setChoice] = useState('')
  const [tableColumns, setTableColumns] = useState<api.DatabaseColumn[]>()
  const [error, setError] = useState('')
  const object = objects?.find(item => objectKey(item) === choice)

  useEffect(() => {
    let active = true
    setObjects(undefined); setChoice(''); setError('')
    api.getDatabaseCatalog(targetId).then(catalog => {
      if (!active) return
      const items:api.DatabaseObject[] = [...catalog.tables.map(t => ({ schema:t.schema, name:t.name, type:'table' as const })), ...catalog.views.map(v => ({ schema:v.schema, name:v.name, type:'view' as const }))]
      setObjects(items)
      const found = completionContext(sql, 0, items).bindings
      if (found.length === 1) setChoice(objectKey(found[0].object))
    }).catch(e => { if (active) setError(errorMessage(e, 'Could not load the tables of this connection.')) })
    return () => { active = false }
  }, [targetId, sql])

  useEffect(() => {
    let active = true
    setTableColumns(undefined)
    if (!object) return
    setError('')
    api.getDatabaseColumns(targetId, object).then(items => { if (active) setTableColumns(items) })
      .catch(e => { if (active) setError(errorMessage(e, 'Could not read the table columns.')) })
    return () => { active = false }
  }, [targetId, object])

  return { objects, choice, setChoice, object, tableColumns, error }
}
