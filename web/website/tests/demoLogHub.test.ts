import assert from 'node:assert/strict'
import { test } from 'node:test'
import * as signalR from '@microsoft/signalr'
import { LogHub } from '../demo/backend/logHub'

test('the app\'s SignalR client connects to the demo hub and receives log events', async () => {
  const hub = new LogHub()
  class DemoClient extends signalR.HttpClient {
    async send(request:signalR.HttpRequest) {
      const controller = new AbortController()
      if (request.abortSignal) request.abortSignal.onabort = () => controller.abort()
      const response = await hub.handle(request.method!, new URL(request.url!), String(request.content ?? ''), controller.signal)
      return new signalR.HttpResponse(response.status, response.statusText, await response.text())
    }
  }
  const connection = new signalR.HubConnectionBuilder().withUrl('http://demo.invalid/hubs/logs', { httpClient:new DemoClient() }).configureLogging(signalR.LogLevel.None).build()
  const received:string[] = []
  connection.on('log', (event:{ deploymentId:string }) => received.push(event.deploymentId))
  await connection.start()
  hub.publish('first')
  hub.publish('second')
  await new Promise(resolve => { setTimeout(resolve, 50) })
  assert.deepEqual(received, ['first', 'second'])
  await connection.stop()
  hub.publish('third')
  assert.deepEqual(received, ['first', 'second'])
})
