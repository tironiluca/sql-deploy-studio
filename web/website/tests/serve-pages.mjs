import { createServer } from 'node:http'
import { stat, readFile } from 'node:fs/promises'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../../pages-dist/', import.meta.url))
const prefix = '/sql-deploy-studio/'
const mime = { '.html':'text/html; charset=utf-8', '.js':'text/javascript; charset=utf-8', '.css':'text/css; charset=utf-8', '.svg':'image/svg+xml', '.png':'image/png', '.xml':'application/xml', '.txt':'text/plain', '.ttf':'font/ttf' }
createServer(async (req,res) => {
  try {
    const pathname = decodeURIComponent(new URL(req.url, 'http://localhost').pathname)
    if (!pathname.startsWith(prefix) || !['GET','HEAD'].includes(req.method)) { res.writeHead(404).end(); return }
    let file = path.resolve(root, pathname.slice(prefix.length))
    if (file !== path.resolve(root) && !file.startsWith(root)) { res.writeHead(404).end(); return }
    if ((await stat(file)).isDirectory()) file = path.join(file,'index.html')
    const data = await readFile(file)
    res.writeHead(200, { 'Content-Type':mime[path.extname(file)] ?? 'application/octet-stream' })
    res.end(req.method === 'HEAD' ? undefined : data)
  } catch { res.writeHead(404).end() }
}).listen(5182, '127.0.0.1')
