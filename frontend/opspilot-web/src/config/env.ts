const configuredApiBaseUrl = import.meta.env.VITE_API_BASE_URL?.trim()
const configuredAuthMode = (import.meta.env.VITE_AUTH_MODE?.trim() || 'development').toLowerCase()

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

if (configuredAuthMode !== 'development' && configuredAuthMode !== 'oidc') {
  throw new Error('VITE_AUTH_MODE must be development or oidc.')
}

export const env = Object.freeze({
  apiBaseUrl: apiUrl.toString().replace(/\/$/, ''),
  authMode: configuredAuthMode as 'development' | 'oidc',
})
