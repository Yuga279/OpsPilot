import '@testing-library/jest-dom/vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import App from './App'

afterEach(() => {
  cleanup()
  window.location.hash = ''
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

describe('OpsPilot shell', () => {
  it('shows development sign-in for an unauthenticated user', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({
      ok: false,
      status: 401,
    }))

    render(<App />)

    expect(await screen.findByText('Choose a demo role')).toBeInTheDocument()
  })

  it('filters the incident list and supports the empty state', async () => {
    window.location.hash = '#incidents'
    vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request) => {
      const url = input.toString()
      if (url.endsWith('/api/me')) {
        return new Response(JSON.stringify({
          userId: '10000000-0000-0000-0000-000000000002',
          tenantId: '11111111-1111-1111-1111-111111111111',
          displayName: 'Demo Engineer',
          email: 'engineer@demo.local',
          role: 'Engineer',
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/incidents')) {
        return new Response(JSON.stringify({ items: [], page: 1, pageSize: 20, total: 0 }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }
      return new Response(null, { status: 404 })
    }))

    render(<App />)
    expect(await screen.findByText('No incidents found')).toBeInTheDocument()
    await screen.findByRole('combobox', { name: 'Filter status' })
  })

  it('shows an incident as read-only for a Viewer', async () => {
    window.location.hash = '#incidents/incident-1'
    vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request) => {
      const url = input.toString()
      if (url.endsWith('/api/me')) {
        return new Response(JSON.stringify({
          userId: '10000000-0000-0000-0000-000000000001',
          tenantId: '11111111-1111-1111-1111-111111111111',
          displayName: 'Demo Viewer',
          email: 'viewer@demo.local',
          role: 'Viewer',
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.endsWith('/api/incidents/incident-1/events')) {
        return new Response(JSON.stringify({ items: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.endsWith('/api/incidents/incident-1')) {
        return new Response(JSON.stringify({
          id: 'incident-1',
          number: 'INC-000001',
          title: 'Payment failures',
          severity: 'High',
          environment: 'Production',
          source: 'Manual',
          status: 'Triaging',
          manualResolution: false,
          createdAtUtc: '2026-12-10T10:00:00Z',
          updatedAtUtc: '2026-12-10T10:00:00Z',
          manualTransitions: ['Resolved'],
        }), { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"one"' } })
      }
      return new Response(null, { status: 404 })
    }))

    render(<App />)
    expect(await screen.findByText('Payment failures')).toBeInTheDocument()
    expect(screen.queryByText('Resolve')).not.toBeInTheDocument()
  })

  it('offers reload when an incident update conflicts', async () => {
    window.location.hash = '#incidents/incident-1'
    vi.stubGlobal('fetch', vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const url = input.toString()
      if (url.endsWith('/api/me')) {
        return new Response(JSON.stringify({
          userId: '10000000-0000-0000-0000-000000000002',
          tenantId: '11111111-1111-1111-1111-111111111111',
          displayName: 'Demo Engineer',
          email: 'engineer@demo.local',
          role: 'Engineer',
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.endsWith('/api/incidents/incident-1/events')) {
        return new Response(JSON.stringify({ items: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.endsWith('/api/incidents/incident-1') && init?.method === 'PATCH') {
        return new Response(null, { status: 412 })
      }
      if (url.endsWith('/api/incidents/incident-1')) {
        return new Response(JSON.stringify({
          id: 'incident-1',
          number: 'INC-000001',
          title: 'Payment failures',
          severity: 'High',
          environment: 'Production',
          source: 'Manual',
          status: 'Triaging',
          manualResolution: false,
          createdAtUtc: '2026-12-10T10:00:00Z',
          updatedAtUtc: '2026-12-10T10:00:00Z',
          manualTransitions: ['Resolved'],
        }), { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"one"' } })
      }
      return new Response(null, { status: 404 })
    }))

    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Resolve' }))
    fireEvent.change(screen.getByLabelText('Resolution note'), { target: { value: 'Payments recovered' } })
    fireEvent.click(screen.getByRole('button', { name: 'Resolve incident' }))
    expect(await screen.findByText(/Someone else changed this incident\./)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reload latest' })).toBeInTheDocument()
  })
})

const engineer = {
  userId: '10000000-0000-0000-0000-000000000002',
  tenantId: '11111111-1111-1111-1111-111111111111',
  displayName: 'Demo Engineer',
  email: 'engineer@demo.local',
  role: 'Engineer',
}

const incident = {
  id: 'incident-1',
  number: 'INC-000001',
  title: 'Payment failures',
  description: 'Card payments failing in EU',
  severity: 'High',
  environment: 'Production',
  source: 'Manual',
  status: 'Triaging',
  manualResolution: false,
  createdAtUtc: '2026-12-10T10:00:00Z',
  updatedAtUtc: '2026-12-10T10:00:00Z',
  manualTransitions: ['Investigating', 'Resolved'],
}

function jsonResponse(body: unknown, status = 200, headers: Record<string, string> = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })
}

type Handler = (url: string, init?: RequestInit) => Response | undefined

function stubApi(me: unknown, handler: Handler = () => undefined) {
  const fetchMock = vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
    const url = input.toString()
    const handled = handler(url, init)
    if (handled) return handled
    if (url.endsWith('/api/me')) return me ? jsonResponse(me) : new Response(null, { status: 401 })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

describe('dashboard and navigation', () => {
  it('lands a signed-in user on an empty dashboard', async () => {
    stubApi(engineer)
    render(<App />)
    expect(await screen.findByRole('heading', { level: 1, name: 'Dashboard' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Dashboard/, current: 'page' })).toBeInTheDocument()
    expect(screen.getByLabelText('Open incidents: no data yet')).toBeInTheDocument()
    expect(screen.getByText('No trend data yet')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Declare an incident/ })).toHaveAttribute('href', '#incidents/new')
    expect(document.title).toBe('Dashboard · OpsPilot')
  })

  it('shows live dashboard metrics, service health and recent activity', async () => {
    stubApi(engineer, url => url.includes('/api/dashboard/summary?utcOffsetMinutes=') ? jsonResponse({
      openIncidents: 3,
      criticalOrHighOpen: 2,
      awaitingApproval: 1,
      resolvedLast7Days: 2,
      meanTimeToResolveMinutes: 90,
      services: [{ serviceId: 's1', serviceName: 'Payments API', openIncidents: 2, criticalOrHighOpen: 1 }],
      recentActivity: [{ eventId: 'e1', incidentId: 'incident-1', incidentNumber: 'INC-000001', incidentTitle: 'Payment failures', type: 'StatusChanged', fieldName: 'Status', fromValue: 'Triaging', toValue: 'AwaitingApproval', occurredAtUtc: new Date().toISOString() }],
      trend: Array.from({ length: 30 }, (_, i) => ({
        date: new Date(Date.UTC(2026, 10, 11 + i)).toISOString().slice(0, 10),
        critical: i === 29 ? 1 : 0, high: i === 29 ? 1 : 0, medium: i === 20 ? 2 : 0, low: 0,
      })),
      generatedAtUtc: new Date().toISOString(),
    }) : undefined)
    render(<App />)
    expect(await screen.findByLabelText('Open incidents: 3')).toBeInTheDocument()
    expect(screen.getByRole('img', { name: /4 incidents opened in the last 30 days/ })).toBeInTheDocument()
    const plot = screen.getByRole('group', { name: /Incidents opened per day/ })
    fireEvent.focus(plot)
    expect(screen.getByRole('status')).toHaveTextContent('2 opened')
    fireEvent.keyDown(plot, { key: 'Home' })
    expect(screen.getByRole('status')).toHaveTextContent('0 opened')
    fireEvent.click(screen.getByRole('button', { name: 'View as table' }))
    expect(screen.getAllByRole('row')).toHaveLength(3)
    expect(screen.getByLabelText('Critical & high: 2')).toBeInTheDocument()
    expect(screen.getByLabelText('Awaiting approval: 1')).toBeInTheDocument()
    expect(screen.getByLabelText('Mean time to resolve: 1h 30m')).toBeInTheDocument()
    expect(screen.getByText('Payments API')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Moved to Awaiting approval/ })).toHaveAttribute('href', '#incidents/incident-1')
  })

  it('reports a dashboard load failure and keeps placeholders', async () => {
    stubApi(engineer, url => url.includes('/api/dashboard/summary?utcOffsetMinutes=') ? new Response(null, { status: 500 }) : undefined)
    render(<App />)
    expect(await screen.findByRole('alert')).toHaveTextContent('Dashboard data could not be loaded.')
    expect(screen.getByLabelText('Open incidents: no data yet')).toBeInTheDocument()
  })

  it('hides response actions on the dashboard for a Viewer', async () => {
    stubApi({ ...engineer, displayName: 'Demo Viewer', role: 'Viewer' })
    render(<App />)
    await screen.findByRole('heading', { level: 1, name: 'Dashboard' })
    expect(screen.queryByRole('link', { name: /New incident/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /Declare an incident/ })).not.toBeInTheDocument()
  })

  it('shows a not-found page for unknown routes', async () => {
    window.location.hash = '#does-not-exist'
    stubApi(engineer)
    render(<App />)
    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument()
  })

  it('moves focus with the skip link without changing the route', async () => {
    window.location.hash = '#dashboard'
    stubApi(engineer)
    render(<App />)
    await screen.findByRole('heading', { level: 1, name: 'Dashboard' })
    fireEvent.click(screen.getByText('Skip to content'))
    expect(window.location.hash).toBe('#dashboard')
    expect(document.activeElement).toHaveAttribute('id', 'main-content')
  })

  it('signs out and returns to role selection', async () => {
    const fetchMock = stubApi(engineer, url => url.endsWith('/api/auth/sign-out') ? new Response(null, { status: 204 }) : undefined)
    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Sign out' }))
    expect(await screen.findByText('Choose a demo role')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([url, init]) => url.toString().endsWith('/api/auth/sign-out') && init?.method === 'POST')).toBe(true)
  })

  it('blocks a Viewer from the create incident page', async () => {
    window.location.hash = '#incidents/new'
    stubApi({ ...engineer, role: 'Viewer' })
    render(<App />)
    expect(await screen.findByRole('heading', { name: 'You can’t create incidents' })).toBeInTheDocument()
  })
})

describe('incident workflows', () => {
  it('requires a resolution note before resolving', async () => {
    window.location.hash = '#incidents/incident-1'
    const fetchMock = stubApi(engineer, (url) => {
      if (url.endsWith('/events?pageSize=100')) return jsonResponse({ items: [] })
      if (url.endsWith('/api/incidents/incident-1')) return jsonResponse(incident, 200, { ETag: '"one"' })
      return undefined
    })
    render(<App />)
    expect(await screen.findByText('Card payments failing in EU')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Resolve' }))
    fireEvent.click(screen.getByRole('button', { name: 'Resolve incident' }))
    expect(await screen.findByText('Enter a resolution note before resolving this incident.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PATCH')).toBe(false)
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    expect(screen.getByRole('button', { name: 'Move to Investigating' })).toBeInTheDocument()
  })

  it('refreshes the timeline after a successful status change', async () => {
    window.location.hash = '#incidents/incident-1'
    let eventCalls = 0
    stubApi(engineer, (url, init) => {
      if (url.endsWith('/events?pageSize=100')) {
        eventCalls++
        return jsonResponse({ items: eventCalls > 1 ? [{ id: 'e1', type: 'StatusChanged', actorId: 'u', occurredAtUtc: '2026-12-10T10:05:00Z', fieldName: 'Status', fromValue: 'Triaging', toValue: 'Investigating' }] : [] })
      }
      if (url.endsWith('/api/incidents/incident-1') && init?.method === 'PATCH') {
        return jsonResponse({ ...incident, status: 'Investigating', manualTransitions: ['Resolved'] }, 200, { ETag: '"two"' })
      }
      if (url.endsWith('/api/incidents/incident-1')) return jsonResponse(incident, 200, { ETag: '"one"' })
      return undefined
    })
    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Move to Investigating' }))
    expect(await screen.findByText('Status updated to Investigating.')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByText('Status changed')).toBeInTheDocument())
  })

  it('shows the server validation detail when creating an incident fails', async () => {
    window.location.hash = '#incidents/new'
    stubApi(engineer, (url, init) => {
      if (url.endsWith('/api/services')) return jsonResponse([])
      if (url.endsWith('/api/incidents') && init?.method === 'POST') {
        return jsonResponse({ title: 'Validation failed', detail: 'The selected service is invalid.' }, 400)
      }
      return undefined
    })
    render(<App />)
    fireEvent.change(await screen.findByRole('textbox', { name: /Title/ }), { target: { value: 'Checkout down' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create incident' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('The selected service is invalid.')
  })

  it('validates an empty title without calling the API', async () => {
    window.location.hash = '#incidents/new'
    const fetchMock = stubApi(engineer, url => url.endsWith('/api/services') ? jsonResponse([]) : undefined)
    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Create incident' }))
    expect(await screen.findByText('Enter a title that describes the disruption.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  })
})
