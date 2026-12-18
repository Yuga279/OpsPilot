import './App.css'
import * as React from 'react'
import { env } from './config/env'
import { api, clearAntiforgeryToken } from './api/client'
import type { Me } from './api/types'
import { DashboardPage } from './dashboard/DashboardPage'
import { IncidentListPage } from './incidents/IncidentListPage'
import { IncidentCreatePage } from './incidents/IncidentCreatePage'
import { IncidentDetailPage } from './incidents/IncidentDetailPage'
import { KnowledgePage } from './knowledge/KnowledgePage'
import { DocumentDetailPage } from './knowledge/DocumentDetailPage'
import { SearchPage } from './knowledge/SearchPage'
import { ApprovalPage } from './remediation/ApprovalPage'
import { ApprovalsInboxPage } from './remediation/ApprovalsInboxPage'
import { AuditPage } from './remediation/AuditPage'
import { ReportPage } from './remediation/ReportPage'
import { AlertIntegrationsPage } from './alerting/AlertIntegrationsPage'
import { defaultHash, parseRoute, sectionOf, titleOf, useHash } from './routing'
import type { Route, Section } from './routing'

const seededUsers = [
  { id: '10000000-0000-0000-0000-000000000001', label: 'Viewer', summary: 'Read-only access to incidents and knowledge' },
  { id: '10000000-0000-0000-0000-000000000002', label: 'Engineer', summary: 'Create and progress incidents, upload runbooks' },
  { id: '10000000-0000-0000-0000-000000000003', label: 'Approver', summary: 'Everything an engineer can do, plus approvals' },
  { id: '10000000-0000-0000-0000-000000000004', label: 'Admin', summary: 'Manages users and knowledge; cannot approve remediation' },
] as const

const navigation: { section: Section; href: string; label: string; soon?: boolean; adminOnly?: boolean }[] = [
  { section: 'dashboard', href: '#dashboard', label: 'Dashboard' },
  { section: 'incidents', href: '#incidents', label: 'Incidents' },
  { section: 'knowledge', href: '#knowledge', label: 'Knowledge' },
  { section: 'search', href: '#search', label: 'Search' },
  { section: 'approvals', href: '#approvals', label: 'Approvals' },
  { section: 'audit', href: '#audit', label: 'Audit', soon: true },
  { section: 'alert-integrations', href: '#alert-integrations', label: 'Alert integrations', adminOnly: true },
]

function focusMain() {
  const main = document.getElementById('main-content')
  main?.focus({ preventScroll: true })
}

function App() {
  const hash = useHash()
  const route = parseRoute(hash)
  const activeSection = sectionOf(route)
  const [me, setMe] = React.useState<Me | null>(null)
  const [loading, setLoading] = React.useState(true)
  const [error, setError] = React.useState<string | null>(null)
  const [signingIn, setSigningIn] = React.useState<string | null>(null)
  const [signInError, setSignInError] = React.useState<string | null>(null)
  const [signingOut, setSigningOut] = React.useState(false)
  const isFirstRoute = React.useRef(true)

  const fetchMe = React.useCallback(() => fetch(`${env.apiBaseUrl}/api/me`, { credentials: 'include' })
    .then(response => response.ok ? response.json() as Promise<Me> : null)
    .then(value => setMe(value))
    .catch(() => setError('Unable to reach the OpsPilot API. Check that the API is running, then retry.'))
    .finally(() => setLoading(false)), [])

  React.useEffect(() => { void fetchMe() }, [fetchMe])

  function retryConnection() {
    setLoading(true)
    setError(null)
    void fetchMe()
  }

  React.useEffect(() => {
    document.title = me ? `${titleOf(route)} · OpsPilot` : 'OpsPilot'
  })

  // Move focus to the new page on navigation so keyboard and screen-reader users land on its content.
  React.useEffect(() => {
    if (isFirstRoute.current) { isFirstRoute.current = false; return }
    window.scrollTo({ top: 0 })
    const main = document.getElementById('main-content')
    if (main && !main.contains(document.activeElement)) focusMain()
  }, [hash])

  async function signIn(userId: string) {
    setSigningIn(userId)
    setSignInError(null)
    try {
      const response = await fetch(`${env.apiBaseUrl}/api/dev/sign-in`, {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ userId }),
      })
      if (!response.ok) throw new Error('Development sign-in failed.')
      setMe(await response.json() as Me)
      if (!window.location.hash) window.location.hash = defaultHash
    } catch {
      setSignInError('Sign-in failed. Check that the API is available and try again.')
    } finally {
      setSigningIn(null)
    }
  }

  async function signOut() {
    setSigningOut(true)
    try {
      await api<void>('/api/auth/sign-out', { method: 'POST' })
    } catch {
      // The session cookie is cleared server-side when reachable; locally we still return to sign-in.
    } finally {
      clearAntiforgeryToken()
      setSigningOut(false)
      setMe(null)
      window.location.hash = ''
    }
  }

  function signInWithOidc() {
    window.location.assign(`${env.apiBaseUrl}/api/auth/sign-in`)
  }

  return (
    <div className="shell">
      <a className="skip-link" href="#main-content" onClick={event => { event.preventDefault(); focusMain() }}>Skip to content</a>
      <header className="app-header">
        <div className="topbar">
          <a className="brand" href={defaultHash} aria-label="OpsPilot home">
            <span className="brand-mark" aria-hidden="true"><span /></span>
            <span className="brand-copy"><strong>OpsPilot</strong><small>Operations workspace</small></span>
          </a>
          <div className="header-right">
            <span className="environment"><span className="environment-dot" aria-hidden="true" />{env.authMode === 'development' ? 'Local environment' : 'Production environment'}</span>
            {me && <div className="user-chip">
              <span className="user-avatar" aria-hidden="true">{me.displayName.slice(0, 1).toUpperCase()}</span>
              <span className="user-copy"><strong>{me.displayName}</strong><small>{me.role}</small></span>
              <button type="button" className="text-button sign-out" disabled={signingOut} onClick={() => void signOut()}>{signingOut ? 'Signing out…' : 'Sign out'}</button>
            </div>}
          </div>
        </div>
        {me && <nav className="navigation" aria-label="Primary">
          {navigation.filter(item => !item.adminOnly || me.role === 'Admin').map(item => (
            <a key={item.section} href={item.href} aria-current={activeSection === item.section ? 'page' : undefined}>
              <span className={`nav-icon nav-icon-${item.section}`} aria-hidden="true" />
              {item.label}
              {item.soon && <span className="nav-soon">Soon</span>}
            </a>
          ))}
        </nav>}
      </header>
      <main id="main-content" tabIndex={-1}>
        {loading ? (
          <section className="content"><p role="status" className="loading-state"><span className="spinner" />Loading OpsPilot…</p></section>
        ) : error ? (
          <section className="content service-error" role="alert">
            <p className="eyebrow">CONNECTION ISSUE</p><h1>OpsPilot is temporarily unavailable</h1><p>{error}</p>
            <button className="primary-button" type="button" onClick={retryConnection}>Retry connection</button>
          </section>
        ) : !me && env.authMode === 'development' ? (
          <section className="welcome" aria-labelledby="welcome-title">
            <div className="welcome-copy">
              <p className="eyebrow"><span className="eyebrow-mark" />Development workspace</p>
              <h1 id="welcome-title">Operational clarity, from the first signal.</h1>
              <p className="intro">Explore incidents and runbooks in your OpsPilot workspace. Choose a demo role to continue.</p>
            </div>
            <div className="signin-card">
              <div><p className="eyebrow">GET STARTED</p><h2>Choose a demo role</h2><p>Each role previews a different level of access to the incident workflow.</p></div>
              {signInError && <p role="alert" className="inline-alert signin-error">{signInError}</p>}
              <div className="user-picker">
                {seededUsers.map(user => (
                  <button key={user.id} type="button" disabled={signingIn !== null} aria-busy={signingIn === user.id} onClick={() => void signIn(user.id)}>
                    <span className="role-avatar" aria-hidden="true">{user.label.slice(0, 1)}</span>
                    <span className="role-copy"><span>Continue as <strong>{user.label}</strong></span><small>{user.summary}</small></span>
                    <span className="role-arrow" aria-hidden="true">{signingIn === user.id ? <span className="spinner" /> : '→'}</span>
                  </button>
                ))}
              </div>
            </div>
          </section>
        ) : !me ? (
          <section className="welcome" aria-labelledby="welcome-title">
            <div className="welcome-copy">
              <p className="eyebrow"><span className="eyebrow-mark" />OpsPilot workspace</p>
              <h1 id="welcome-title">Operational clarity, from the first signal.</h1>
              <p className="intro">Sign in with your organization account to continue to OpsPilot.</p>
            </div>
            <div className="signin-card">
              <div><p className="eyebrow">GET STARTED</p><h2>Sign in to OpsPilot</h2><p>Your organization account determines your tenant and role permissions.</p></div>
              <button type="button" className="primary-button" onClick={signInWithOidc}>Sign in</button>
            </div>
          </section>
        ) : (
          <RouteView route={route} me={me} />
        )}
      </main>
    </div>
  )
}

function RouteView({ route, me }: { route: Route; me: Me }) {
  switch (route.name) {
    case 'dashboard': return <DashboardPage me={me} />
    case 'incidents': return <IncidentListPage me={me} />
    case 'incident-new': return me.role === 'Viewer' ? <AccessDenied /> : <IncidentCreatePage />
    case 'incident': return <IncidentDetailPage me={me} id={route.id} />
    case 'knowledge': return <KnowledgePage role={me.role} />
    case 'document': return <DocumentDetailPage id={route.id} role={me.role} />
    case 'search': return <SearchPage />
    case 'approvals': return <ApprovalsInboxPage me={me} />
    case 'approval': return <ApprovalPage me={me} id={route.id} />
    case 'incident-report': return <ReportPage id={route.id} />
    case 'incident-audit': return <AuditPage me={me} id={route.id} />
    case 'audit': return <ComingSoon title="Audit" description="Trace every action taken in your workspace. This area is planned for a later release." />
    case 'alert-integrations': return me.role === 'Admin' ? <AlertIntegrationsPage /> : <AdminOnly />
    case 'not-found': return <NotFound />
  }
}

function ComingSoon({ title, description }: { title: string; description: string }) {
  return (
    <section className="content workspace-placeholder" aria-labelledby="placeholder-title">
      <p className="eyebrow">COMING SOON</p>
      <h1 id="placeholder-title">{title}</h1>
      <p className="page-description">{description}</p>
      <div className="placeholder-actions">
        <a className="secondary-link" href={defaultHash}>Go to dashboard</a>
        <a className="secondary-link" href="#incidents">View incidents</a>
      </div>
    </section>
  )
}

function NotFound() {
  return (
    <section className="content workspace-placeholder" aria-labelledby="not-found-title">
      <p className="eyebrow">404</p>
      <h1 id="not-found-title">Page not found</h1>
      <p className="page-description">The page you were looking for does not exist or has moved.</p>
      <div className="placeholder-actions"><a className="primary-link" href={defaultHash}>Go to dashboard</a></div>
    </section>
  )
}

function AdminOnly() {
  return (
    <section className="content workspace-placeholder" aria-labelledby="admin-only-title">
      <p className="eyebrow">ACCESS RESTRICTED</p>
      <h1 id="admin-only-title">Alert integrations</h1>
      <p className="page-description">Only Admins can manage alert integrations.</p>
      <div className="placeholder-actions"><a className="secondary-link" href={defaultHash}>Go to dashboard</a></div>
    </section>
  )
}

function AccessDenied() {
  return (
    <section className="content workspace-placeholder" aria-labelledby="denied-title">
      <p className="eyebrow">ACCESS RESTRICTED</p>
      <h1 id="denied-title">You can’t create incidents</h1>
      <p className="page-description">Your role has read-only access. Ask an engineer or administrator to declare the incident.</p>
      <div className="placeholder-actions"><a className="secondary-link" href="#incidents">Back to incidents</a></div>
    </section>
  )
}

export default App
