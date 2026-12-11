import '@testing-library/jest-dom/vitest'
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

describe('oidc antiforgery client and shell', () => {
  beforeEach(() => {
    vi.resetModules()
    vi.doMock('../config/env', () => ({
      env: Object.freeze({
        apiBaseUrl: 'https://api.example.com',
        authMode: 'oidc' as const,
      }),
    }))
  })

  afterEach(() => {
    cleanup()
    vi.doUnmock('../config/env')
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('attaches X-OpsPilot-Antiforgery on mutations, skips GET, and retries once on stale token', async () => {
    const fetchMock = vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const url = input.toString()
      if (url === 'https://api.example.com/api/auth/antiforgery') {
        const count = fetchMock.mock.calls.filter(([u]) => u.toString().endsWith('/api/auth/antiforgery')).length
        return new Response(JSON.stringify({ token: `af-token-${count}` }), { status: 200 })
      }
      if (url === 'https://api.example.com/api/incidents' && (!init?.method || init.method === 'GET')) {
        return new Response(JSON.stringify({ items: [] }), { status: 200 })
      }
      if (url === 'https://api.example.com/api/incidents' && init?.method === 'POST') {
        const headers = init.headers as Record<string, string>
        if (headers['X-OpsPilot-Antiforgery'] === 'af-token-1') {
          return new Response(JSON.stringify({ type: 'https://opspilot.local/problems/antiforgery_validation_failed' }), { status: 400 })
        }
        return new Response(JSON.stringify({ id: 'inc-1' }), { status: 201 })
      }
      return new Response(null, { status: 204 })
    })
    vi.stubGlobal('fetch', fetchMock)

    const { api, clearAntiforgeryToken } = await import('./client')

    // GET does not fetch antiforgery token
    await api('/api/incidents')
    expect(fetchMock).toHaveBeenCalledTimes(1)

    // POST fetches af-token-1, gets 400 antiforgery_validation_failed, refreshes to af-token-2 and retries
    const result = await api<{ id: string }>('/api/incidents', {
      method: 'POST',
      body: JSON.stringify({ title: 'DB pool exhausted' }),
    })
    expect(result.response.status).toBe(201)
    expect(result.value.id).toBe('inc-1')

    const patchCall = fetchMock.mock.calls.at(-1)
    expect((patchCall?.[1]?.headers as Record<string, string> | undefined)?.['X-OpsPilot-Antiforgery']).toBe('af-token-2')

    clearAntiforgeryToken()
    await api('/api/incidents/inc-1', { method: 'DELETE' })
    const deleteCall = fetchMock.mock.calls.at(-1)
    expect((deleteCall?.[1]?.headers as Record<string, string> | undefined)?.['X-OpsPilot-Antiforgery']).toBe('af-token-3')
  })

  it('sends antiforgery on investigation start and knowledge FormData upload without forcing JSON Content-Type', async () => {
    const fetchMock = vi.fn(async (input: string | URL | Request, _init?: RequestInit) => {
      const url = input.toString()
      if (url.endsWith('/api/auth/antiforgery')) {
        return new Response(JSON.stringify({ token: 'af-shared' }), { status: 200 })
      }
      return new Response(JSON.stringify({ id: 'ok' }), { status: 200 })
    })
    vi.stubGlobal('fetch', fetchMock)

    const { startInvestigation } = await import('../investigation/api')
    const { uploadDocument } = await import('../knowledge/api')

    await startInvestigation('inc-1', 'idem-123')
    const invCall = fetchMock.mock.calls.find(([u]) => u.toString().includes('/investigations'))
    const invHeaders = invCall?.[1]?.headers as Record<string, string>
    expect(invHeaders['X-OpsPilot-Antiforgery']).toBe('af-shared')
    expect(invHeaders['Idempotency-Key']).toBe('idem-123')

    const file = new File(['runbook'], 'runbook.md', { type: 'text/markdown' })
    await uploadDocument(file, 'Runbook', 'ops')
    const uploadCall = fetchMock.mock.calls.find(([u]) => u.toString().includes('/knowledge/documents'))
    const uploadHeaders = uploadCall?.[1]?.headers as Record<string, string>
    expect(uploadHeaders['X-OpsPilot-Antiforgery']).toBe('af-shared')
    expect(uploadHeaders['Content-Type']).toBeUndefined()
  })

  it('shows OIDC sign-in without demo picker when authMode is oidc', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status: 401 })))
    const assignMock = vi.fn()
    vi.stubGlobal('location', { ...window.location, assign: assignMock })

    const { default: App } = await import('../App')
    render(<App />)

    expect(await screen.findByText('Sign in to OpsPilot')).toBeInTheDocument()
    expect(screen.queryByText('Choose a demo role')).not.toBeInTheDocument()
    expect(screen.getByText('Production environment')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
    expect(assignMock).toHaveBeenCalledWith('https://api.example.com/api/auth/sign-in')
  })
})
