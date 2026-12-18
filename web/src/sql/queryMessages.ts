import type { QueryBatchOutcome, QueryResult } from '../api'

// Keep connection cleanup and capture-limit notices visible without repeating
// messages already available inside a batch. Counts preserve repeated messages.
export function additionalQueryMessages(result:QueryResult | undefined, batches:QueryBatchOutcome[]):string[] {
  const captured = new Map<string, number>()
  for (const batch of batches) for (const message of batch.messages ?? []) captured.set(message, (captured.get(message) ?? 0) + 1)
  return (result?.messages ?? []).filter(message => {
    const count = captured.get(message) ?? 0
    if (!count) return true
    captured.set(message, count - 1)
    return false
  })
}
