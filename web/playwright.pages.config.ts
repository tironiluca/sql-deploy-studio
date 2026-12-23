import { defineConfig } from '@playwright/test'

export default defineConfig({
  testDir:'./website/tests/browser',
  fullyParallel:true,
  workers:2,
  retries:0,
  use:{
    baseURL:'http://127.0.0.1:5182/sql-deploy-studio/',
    viewport:{width:1440,height:1000},
    headless:true,
    launchOptions:process.env.PAGES_CHROMIUM_PATH ? {executablePath:process.env.PAGES_CHROMIUM_PATH} : {},
  },
  webServer:{
    command:'node website/tests/serve-pages.mjs',
    url:'http://127.0.0.1:5182/sql-deploy-studio/',
    reuseExistingServer:false,
  },
})
