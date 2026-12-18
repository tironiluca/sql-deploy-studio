import type { QueryBatchOutcome, QueryTargetResult } from '../api'

export type QueryBatchEvent = { type:'batch', targetId:string, targetName:string, batch:QueryBatchOutcome }
export type QueryExecutionEvent = QueryBatchEvent
  | { type:'target', result:QueryTargetResult }
  | { type:'complete', results?:QueryTargetResult[] | null }
  | { type:'error', message:string }

export async function readQueryStream(response:Response, onEvent:(event:QueryExecutionEvent) => void):Promise<QueryTargetResult[]> {
  if (!response.body) throw new Error('The query response has no stream.')
  const reader = response.body.getReader()
  const decoder = new TextDecoder()
  let pending = ''
  let results:QueryTargetResult[] | undefined
  const targets = new Map<string, QueryTargetResult>()
  function line(value:string) {
    if (!value.trim()) return
    const event = JSON.parse(value) as QueryExecutionEvent
    if (event.type === 'error') throw new Error(event.message)
    if (event.type === 'target') targets.set(event.result.targetId, event.result)
    if (event.type === 'complete') results = event.results ?? [...targets.values()]
    onEvent(event)
  }
  try {
    while (true) {
      const { value, done } = await reader.read()
      pending += decoder.decode(value, { stream:!done })
      let end:number
      while ((end = pending.indexOf('\n')) >= 0) {
        line(pending.slice(0, end)); pending = pending.slice(end + 1)
      }
      if (done) { line(pending); break }
    }
    if (!results) throw new Error('The connection closed before execution finished. Check completed batch outcomes before running SQL again.')
    return results
  } finally { await reader.cancel().catch(() => {}); reader.releaseLock() }
}
