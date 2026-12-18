import { defineConfig } from '@playwright/test'

export default defineConfig({
  testDir:'./tests/browser',
  fullyParallel:true,
  use:{ baseURL:'http://127.0.0.1:5178', viewport:{ width:1440, height:1100 }, headless:true },
  webServer:{ command:'npm run dev -- --host 127.0.0.1 --port 5178 --strictPort', url:'http://127.0.0.1:5178', reuseExistingServer:!process.env.CI },
})
