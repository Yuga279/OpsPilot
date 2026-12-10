import './App.css'
import * as React from 'react'
import { env } from './config/env'
import { KnowledgePage } from './knowledge/KnowledgePage'
import { DocumentDetailPage } from './knowledge/DocumentDetailPage'
import { SearchPage } from './knowledge/SearchPage'

type Me = {
  userId: string
  tenantId: string
  displayName: string
  email: string
  role: 'Viewer' | 'Engineer' | 'Approver' | 'Admin'
}

const seededUsers = [
  { id: '10000000-0000-0000-0000-000000000001', label: 'Viewer' },
  { id: '10000000-0000-0000-0000-000000000002', label: 'Engineer' },
  { id: '10000000-0000-0000-0000-000000000003', label: 'Approver' },
  { id: '10000000-0000-0000-0000-000000000004', label: 'Admin' },
] as const

function useHash() {
  const [hash, setHash] = React.useState(window.location.hash)
  React.useEffect(() => {
    const onChange = () => setHash(window.location.hash)
    window.addEventListener('hashchange', onChange)
    return () => window.removeEventListener('hashchange', onChange)
  }, [])
  return hash
}

function App() {
  const hash = useHash()
  const [me, setMe] = React.useState<Me | null>(null)
  const [loading, setLoading] = React.useState(true)
  const [error, setError] = React.useState<string | null>(null)

  React.useEffect(() => {
    fetch(`${env.apiBaseUrl}/api/me`, { credentials: 'include' })
      .then(response => response.ok ? response.json() as Promise<Me> : null)
      .then(value => setMe(value))
      .catch(() => setError('Unable to reach the OpsPilot API.'))
      .finally(() => setLoading(false))
  }, [])

  async function signIn(userId: string) {
    setLoading(true)
    setError(null)
    const response = await fetch(`${env.apiBaseUrl}/api/dev/sign-in`, {
      method: 'POST',
      credentials: 'include',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ userId }),
    })
    if (!response.ok) {
      setError('Development sign-in failed.')
    } else {
      setMe(await response.json() as Me)
    }
    setLoading(false)
  }

  return (
    <main className="shell">
      <header className="topbar">
        <a className="brand" href="/" aria-label="OpsPilot home">
          <span className="brand-mark" aria-hidden="true">O</span>
          <span>OpsPilot</span>
        </a>
        <span className="environment">LOCAL MVP</span>
      </header>

      <nav className="navigation" aria-label="Primary">
        <a href="#incidents">Incidents</a>
        <a href="#knowledge">Knowledge</a>
        <a href="#search">Search</a>
        <a href="#approvals">Approvals</a>
        <a href="#audit">Audit</a>
      </nav>

      {loading ? (
        <section className="welcome"><p role="status">Loading OpsPilot…</p></section>
      ) : error ? (
        <section className="welcome" role="alert"><h1>Service unavailable</h1><p>{error}</p></section>
      ) : !me ? (
        <section className="welcome" aria-labelledby="welcome-title">
          <p className="eyebrow">DEVELOPMENT SIGN-IN</p>
          <h1 id="welcome-title">Choose a seeded user.</h1>
          <div className="user-picker">
            {seededUsers.map(user => (
              <button key={user.id} type="button" onClick={() => void signIn(user.id)}>
                Sign in as {user.label}
              </button>
            ))}
          </div>
        </section>
      ) : hash === '#knowledge' ? (
        <KnowledgePage role={me.role} />
      ) : hash.startsWith('#knowledge/') ? (
        <DocumentDetailPage id={hash.slice('#knowledge/'.length)} role={me.role} />
      ) : hash === '#search' ? (
        <SearchPage />
      ) : (
        <section className="welcome" aria-labelledby="welcome-title">
          <p className="eyebrow">INCIDENT INTELLIGENCE</p>
          <h1 id="welcome-title">Operations, with context.</h1>
          <div className="status-card">
            <span className="status-dot" aria-hidden="true" />
            <div>
              <strong>{me.displayName}</strong>
              <p>{me.email} · Tenant {me.tenantId} · Role {me.role}</p>
            </div>
          </div>
        </section>
      )}
    </main>
  )
}

export default App
