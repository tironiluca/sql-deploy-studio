import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import { fileURLToPath } from 'node:url'
import { readFileSync } from 'node:fs'

const path = (relative:string) => fileURLToPath(new URL(relative, import.meta.url))

export default defineConfig({
  root:path('./website/'),
  base:'./',
  plugins:[
    react(),
    {
      name:'pages-social-image',
      generateBundle() {
        this.emitFile({
          type:'asset', fileName:'images/product-preview.png',
          source:readFileSync(path('../docs/screenshots/query-comparison.png')),
        })
      },
    },
  ],
  build:{
    outDir:path('./pages-dist/'),
    emptyOutDir:true,
    rollupOptions:{ input:{ home:path('./website/index.html'), demo:path('./website/demo/index.html') } },
  },
})
