import { defineConfig, devices } from '@playwright/test'

// The stack is started by scripts/Start-E2EStack.ps1 on its test ports (ADR 0015); this config only drives a browser.
const baseURL = process.env.OPSPILOT_E2E_BASE_URL ?? 'http://localhost:5183'

export default defineConfig({
  testDir: './e2e',
  timeout: 180_000,
  expect: { timeout: 30_000 },
  fullyParallel: false,
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [['list'], ['html', { open: 'never', outputFolder: 'playwright-report' }]] : 'list',
  use: {
    baseURL,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
})
