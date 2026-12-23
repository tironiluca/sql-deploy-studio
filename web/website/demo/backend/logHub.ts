// Speaks enough of the SignalR long-polling protocol for the app's own client to receive log events.

const separator = '\x1e'
type Client = { ready:boolean, queue:string[], waiting?:(response:Response) => void }
const text = (body:string, status = 200) => new Response(status === 204 ? null : body, { status, headers:{ 'Content-Type':'text/plain' } })

export class LogHub {
  private readonly clients = new Map<string, Client>()

  /** Tells every connected page that a deployment changed, like the server's "log" event. */
  publish(deploymentId:string) {
    const message = JSON.stringify({ type:1, target:'log', arguments:[{ deploymentId }] }) + separator
    for (const client of this.clients.values()) if (client.ready) this.send(client, message)
  }
  private send(client:Client, message:string) {
    client.queue.push(message)
    if (!client.waiting) return
    client.waiting(text(client.queue.splice(0).join('')))
    client.waiting = undefined
  }

  async handle(method:string, url:URL, body:string, signal?:AbortSignal | null):Promise<Response> {
    if (url.pathname.endsWith('/negotiate')) {
      const connectionToken = crypto.randomUUID()
      this.clients.set(connectionToken, { ready:false, queue:[''] })
      return Response.json({ negotiateVersion:1, connectionId:crypto.randomUUID(), connectionToken, availableTransports:[{ transport:'LongPolling', transferFormats:['Text'] }] })
    }
    const token = url.searchParams.get('id') ?? ''
    const client = this.clients.get(token)
    if (!client) return text('', 404)
    if (method === 'DELETE') {
      this.clients.delete(token)
      client.waiting?.(text('', 204))
      return text('', 202)
    }
    if (method === 'POST') {
      // The first message picks the protocol and is answered with an empty object; the page sends nothing else.
      if (!client.ready) { client.ready = true; this.send(client, `{}${separator}`) }
      return text('')
    }
    if (client.queue.length) return text(client.queue.splice(0).join(''))
    return new Promise((resolve, reject) => {
      client.waiting = resolve
      signal?.addEventListener('abort', () => { client.waiting = undefined; reject(new DOMException('The request was cancelled.', 'AbortError')) }, { once:true })
    })
  }
}
