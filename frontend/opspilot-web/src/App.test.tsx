import '@testing-library/jest-dom/vitest'
import { cleanup, render, screen } from '@testing-library/react'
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
    vi.stubGlobal('prompt', vi.fn(() => 'Payments recovered'))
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
    await screen.findByText('Resolve')
    await screen.findByRole('button', { name: 'Resolve' }).then(button => button.click())
    expect(await screen.findByText('Someone else changed this incident.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reload latest' })).toBeInTheDocument()
  })
})
