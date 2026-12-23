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
      name:'pages-fixed-names',
      generateBundle() {
        this.emitFile({
          type:'asset', fileName:'images/product-preview.png',
          source:readFileSync(path('../docs/screenshots/query-comparison.png')),
        })
        // The application looks for its icon next to the page that hosts it.
        this.emitFile({ type:'asset', fileName:'demo/sql-deploy-icon.svg', source:readFileSync(path('./public/sql-deploy-icon.svg')) })
      },
    },
  ],
  build:{
    outDir:path('./pages-dist/'),
    emptyOutDir:true,
    rollupOptions:{ input:{ home:path('./website/index.html'), demo:path('./website/demo/index.html') } },
  },
})
