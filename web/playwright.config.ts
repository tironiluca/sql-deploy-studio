import { defineConfig } from '@playwright/test'

const ci = !!process.env.CI

export default defineConfig({
  testDir:'./tests/browser',
  fullyParallel:true,
  workers:ci ? 2 : undefined,
  retries:ci ? 1 : 0,
  expect:{ timeout:ci ? 10_000 : 5_000 },
  use:{ baseURL:'http://127.0.0.1:5178', viewport:{ width:1440, height:1100 }, headless:true },
  // Integration CI has already built the application. Test those artifacts
  // rather than repeatedly waiting for cold dev-server Monaco transforms.
  webServer:{ command:'npm run ' + (ci ? 'preview' : 'dev') + ' -- --host 127.0.0.1 --port 5178 --strictPort', url:'http://127.0.0.1:5178', reuseExistingServer:!ci },
})
