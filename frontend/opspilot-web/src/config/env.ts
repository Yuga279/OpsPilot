const configuredApiBaseUrl = import.meta.env.VITE_API_BASE_URL?.trim()

if (!configuredApiBaseUrl) {
  throw new Error('VITE_API_BASE_URL must be configured.')
}

let apiUrl: URL
try {
  apiUrl = new URL(configuredApiBaseUrl)
} catch {
  throw new Error('VITE_API_BASE_URL must be an absolute HTTP(S) URL.')
}

if (apiUrl.protocol !== 'http:' && apiUrl.protocol !== 'https:') {
  throw new Error('VITE_API_BASE_URL must use HTTP or HTTPS.')
}

export const env = Object.freeze({
  apiBaseUrl: apiUrl.toString().replace(/\/$/, ''),
})
