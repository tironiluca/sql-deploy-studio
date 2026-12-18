import test from 'node:test'
import assert from 'node:assert/strict'
import { readQueryStream, type QueryExecutionEvent } from '../src/sql/queryStream'

test('batch outcomes arrive before completion across split JSON lines and UTF-8 characters', async () => {
  let source!:ReadableStreamDefaultController<Uint8Array>
  const body = new ReadableStream<Uint8Array>({ start(controller) { source = controller } })
  const events:QueryExecutionEvent[] = []
  let observed!:() => void
  const first = new Promise<void>(resolve => { observed = resolve })
  const reading = readQueryStream(new Response(body), event => { events.push(event); observed() })
  const batch = { type:'batch', targetId:'dev', targetName:'Caffè', batch:{ batchNumber:1, startLine:3, endLine:5, succeeded:true, elapsedMilliseconds:10 } }
  const bytes = new TextEncoder().encode(JSON.stringify(batch) + '\n')
  for (const byte of bytes) source.enqueue(Uint8Array.of(byte))
  await first
  assert.deepEqual(events, [batch])
  source.enqueue(new TextEncoder().encode(JSON.stringify({ type:'complete', results:[] })))
  source.close()
  assert.deepEqual(await reading, [])
})

test('an interrupted stream retains batch callbacks and never reports completion', async () => {
  const events:QueryExecutionEvent[] = []
  const response = new Response(JSON.stringify({ type:'batch', targetId:'dev', targetName:'Development', batch:{ batchNumber:1, succeeded:true } }) + '\n')
  await assert.rejects(readQueryStream(response, event => events.push(event)), /closed before execution finished/)
  assert.equal(events.length, 1)
})

test('final results reuse target events without sending result rows twice', async () => {
  const result = { targetId:'dev', targetName:'Development', result:{ columns:['Id'], rows:[[7]], rowCount:1, truncated:false } }
  const response = new Response([JSON.stringify({ type:'target', result }), JSON.stringify({ type:'complete' })].join('\n'))
  assert.deepEqual(await readQueryStream(response, () => {}), [result])
})

test('server errors and malformed lines fail without replaying the request', async () => {
  await assert.rejects(readQueryStream(new Response('{"type":"error","message":"History save failed"}\n'), () => {}), /History save failed/)
  await assert.rejects(readQueryStream(new Response('invalid JSON\n'), () => {}), SyntaxError)
})
