import { configDefaults, defineConfig } from 'vitest/config'

export default defineConfig({
  test: {
    environment: 'jsdom',
    env: { VITE_API_BASE_URL: 'http://localhost:5270' },
    // Playwright specs in e2e/ run against the end-to-end stack, not in Vitest.
    exclude: [...configDefaults.exclude, 'e2e/**'],
  },
})
