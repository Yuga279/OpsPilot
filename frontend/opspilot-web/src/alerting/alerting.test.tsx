import '@testing-library/jest-dom/vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import App from '../App'
import { env } from '../config/env'

afterEach(() => {
  cleanup()
  window.location.hash = ''
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const json = (body: unknown, status = 200, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } })

const me = (role: string) => ({ userId: 'u1', tenantId: 't1', displayName: `Demo ${role}`, email: 'x@demo.local', role })

const integration = (over: Record<string, unknown> = {}) => ({
  id: 'int-1', name: 'Prod Alertmanager', format: 'Alertmanager', keyPrefix: 'abc123',
  defaultSeverity: 'High', defaultEnvironment: 'Production', serviceLabel: 'service', active: true,
  createdAtUtc: '2026-12-10T10:00:00Z', lastUsedAtUtc: null, revokedAtUtc: null,
  ingestPath: '/ingest/v1/alerts/alertmanager', ...over,
})

const incident = (source: string) => ({
  id: 'incident-1', number: 'INC-000001', title: 'Payment failures', severity: 'High', environment: 'Production',
  source, status: 'Triaging', manualResolution: false, createdAtUtc: '2026-12-10T10:00:00Z',
  updatedAtUtc: '2026-12-10T10:00:00Z', manualTransitions: [],
})

type Handler = (url: string, init?: RequestInit) => Response | undefined

function stubApi(role: string, handler: Handler) {
  const fetchMock = vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
    const url = input.toString()
    if (url.endsWith('/api/me')) return json(me(role))
    return handler(url, init) ?? new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const callsTo = (fetchMock: ReturnType<typeof stubApi>, method: string, suffix: string) =>
  fetchMock.mock.calls.filter(([url, init]) => url.toString().endsWith(suffix) && (init?.method ?? 'GET') === method)

describe('alert integrations gating', () => {
  it('shows the nav link only to Admins', async () => {
    window.location.hash = '#dashboard'
    stubApi('Admin', () => undefined)
    render(<App />)
    expect(await screen.findByRole('link', { name: /Alert integrations/ })).toBeInTheDocument()
    cleanup()
    stubApi('Engineer', () => undefined)
    render(<App />)
    await screen.findByText('Demo Engineer')
    expect(screen.queryByRole('link', { name: /Alert integrations/ })).not.toBeInTheDocument()
  })

  it('blocks non-Admins who open the route without calling the API', async () => {
    window.location.hash = '#alert-integrations'
    const fetchMock = stubApi('Engineer', () => undefined)
    render(<App />)
    expect(await screen.findByText('Only Admins can manage alert integrations.')).toBeInTheDocument()
    expect(callsTo(fetchMock, 'GET', '/api/alert-integrations')).toHaveLength(0)
  })
})

describe('alert integrations page', () => {
  it('shows the empty state', async () => {
    window.location.hash = '#alert-integrations'
    stubApi('Admin', url => url.endsWith('/api/alert-integrations') ? json([]) : undefined)
    render(<App />)
    expect(await screen.findByText('No alert integrations yet')).toBeInTheDocument()
  })

  it('creates an integration and shows the key once with the Alertmanager snippet', async () => {
    window.location.hash = '#alert-integrations'
    const created = integration()
    const fetchMock = stubApi('Admin', (url, init) => {
      if (url.endsWith('/api/alert-integrations') && init?.method === 'POST') return json({ integration: created, key: 'opsk_abc123_SECRET' }, 201)
      if (url.endsWith('/api/alert-integrations')) return json([])
    })
    render(<App />)
    await screen.findByText('No alert integrations yet')
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Prod Alertmanager' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create integration' }))

    expect(await screen.findByText('This key is shown only once.')).toBeInTheDocument()
    expect(screen.getByTestId('integration-key')).toHaveTextContent('opsk_abc123_SECRET')
    const snippet = screen.getByLabelText('Alertmanager configuration')
    expect(snippet).toHaveTextContent(`url: ${env.apiBaseUrl}/ingest/v1/alerts/alertmanager`)
    expect(snippet).toHaveTextContent('credentials: opsk_abc123_SECRET')
    expect(screen.getByLabelText('Grafana configuration')).toHaveTextContent('Authorization header scheme: Bearer')

    const post = callsTo(fetchMock, 'POST', '/api/alert-integrations')[0][1]
    expect(JSON.parse(post!.body as string)).toMatchObject({ name: 'Prod Alertmanager', format: 'Alertmanager', serviceLabel: 'service' })

    fireEvent.click(screen.getByRole('button', { name: 'I have saved the key' }))
    expect(screen.queryByText('opsk_abc123_SECRET')).not.toBeInTheDocument()
    expect(screen.getByText('opsk_abc123_…')).toBeInTheDocument()
  })

  it('shows a curl example for the Generic format', async () => {
    window.location.hash = '#alert-integrations'
    const created = integration({ format: 'Generic', ingestPath: '/ingest/v1/alerts/generic' })
    stubApi('Admin', (url, init) => {
      if (url.endsWith('/api/alert-integrations') && init?.method === 'POST') return json({ integration: created, key: 'opsk_abc123_SECRET' }, 201)
      if (url.endsWith('/api/alert-integrations')) return json([])
    })
    render(<App />)
    await screen.findByText('No alert integrations yet')
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Generic' } })
    fireEvent.change(screen.getByLabelText('Format'), { target: { value: 'Generic' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create integration' }))
    const snippet = await screen.findByLabelText('Generic webhook (curl) configuration')
    expect(snippet).toHaveTextContent('Authorization: Bearer opsk_abc123_SECRET')
    expect(snippet).toHaveTextContent('"title":"Disk almost full on web-1"')
  })

  it('shows the conflict message when the name is taken', async () => {
    window.location.hash = '#alert-integrations'
    stubApi('Admin', (url, init) => {
      if (url.endsWith('/api/alert-integrations') && init?.method === 'POST') return json({ detail: 'An integration named "X" already exists.' }, 409)
      if (url.endsWith('/api/alert-integrations')) return json([])
    })
    render(<App />)
    await screen.findByText('No alert integrations yet')
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'X' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create integration' }))
    expect(await screen.findByText('An integration named "X" already exists.')).toBeInTheDocument()
  })

  it('rotates only after confirmation and shows the new key', async () => {
    window.location.hash = '#alert-integrations'
    const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true)
    const fetchMock = stubApi('Admin', (url, init) => {
      if (url.endsWith('/api/alert-integrations/int-1/rotate') && init?.method === 'POST') return json({ integration: integration({ keyPrefix: 'zzz999' }), key: 'opsk_zzz999_NEW' })
      if (url.endsWith('/api/alert-integrations')) return json([integration()])
    })
    render(<App />)
    const button = await screen.findByRole('button', { name: 'Rotate key for Prod Alertmanager' })
    fireEvent.click(button)
    expect(callsTo(fetchMock, 'POST', '/rotate')).toHaveLength(0)
    fireEvent.click(button)
    expect(await screen.findByTestId('integration-key')).toHaveTextContent('opsk_zzz999_NEW')
    expect(callsTo(fetchMock, 'POST', '/api/alert-integrations/int-1/rotate')).toHaveLength(1)
    expect(confirm).toHaveBeenCalledTimes(2)
  })

  it('revokes only after confirmation, and hides actions for revoked rows', async () => {
    window.location.hash = '#alert-integrations'
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    let revoked = false
    const fetchMock = stubApi('Admin', (url, init) => {
      if (url.endsWith('/api/alert-integrations/int-1') && init?.method === 'DELETE') { revoked = true; return new Response(null, { status: 204 }) }
      if (url.endsWith('/api/alert-integrations')) return json([integration(revoked ? { active: false, revokedAtUtc: '2026-12-11T10:00:00Z' } : {})])
    })
    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Revoke Prod Alertmanager' }))
    expect(await screen.findByText('Revoked')).toBeInTheDocument()
    expect(callsTo(fetchMock, 'DELETE', '/api/alert-integrations/int-1')).toHaveLength(1)
    expect(screen.queryByRole('button', { name: 'Revoke Prod Alertmanager' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Deactivate|Activate/ })).not.toBeInTheDocument()
  })

  it('does not revoke when the confirmation is declined', async () => {
    window.location.hash = '#alert-integrations'
    vi.spyOn(window, 'confirm').mockReturnValue(false)
    const fetchMock = stubApi('Admin', url => url.endsWith('/api/alert-integrations') ? json([integration()]) : undefined)
    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Revoke Prod Alertmanager' }))
    expect(callsTo(fetchMock, 'DELETE', '/api/alert-integrations/int-1')).toHaveLength(0)
  })

  it('toggles active through PATCH', async () => {
    window.location.hash = '#alert-integrations'
    const fetchMock = stubApi('Admin', (url, init) => {
      if (url.endsWith('/api/alert-integrations/int-1') && init?.method === 'PATCH') return json(integration({ active: false }))
      if (url.endsWith('/api/alert-integrations')) return json([integration()])
    })
    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Deactivate Prod Alertmanager' }))
    expect(await screen.findByRole('button', { name: 'Activate Prod Alertmanager' })).toBeInTheDocument()
    expect(JSON.parse(callsTo(fetchMock, 'PATCH', '/api/alert-integrations/int-1')[0][1]!.body as string)).toEqual({ active: false })
  })
})

describe('incident alerts panel', () => {
  const alertsHandler = (list: unknown, source = 'Alert'): Handler => url => {
    if (url.endsWith('/events')) return json({ items: [] })
    if (url.endsWith('/alerts')) return json(list)
    if (url.endsWith('/api/incidents/incident-1')) return json(incident(source), 200, { ETag: '"one"' })
  }
  const firing = {
    id: 'a1', fingerprint: 'f', alertName: 'HighErrorRate', status: 'Firing', labels: { service: 'payment-api', severity: 'page' },
    annotations: {}, generatorUrl: 'https://grafana.example/alert/1', startsAtUtc: '2026-12-10T10:00:00Z', endsAtUtc: null,
    firstSeenAtUtc: '2026-12-10T10:00:00Z', lastSeenAtUtc: '2026-12-10T10:05:00Z',
  }

  it('lists firing alerts with labels and a safe source link', async () => {
    window.location.hash = '#incidents/incident-1'
    stubApi('Viewer', alertsHandler({ items: [firing, { ...firing, id: 'a2', alertName: 'Bad', generatorUrl: 'javascript:alert(1)' }], allCleared: false }))
    render(<App />)
    const panel = (await screen.findByRole('heading', { name: 'Alerts' })).closest('section')!
    expect(await within(panel).findByText('HighErrorRate')).toBeInTheDocument()
    expect(within(panel).getAllByText('Firing')).toHaveLength(2)
    expect(within(panel).getAllByText('service=payment-api').length).toBeGreaterThan(0)
    const links = within(panel).getAllByRole('link', { name: 'View in source' })
    expect(links).toHaveLength(1)
    expect(links[0]).toHaveAttribute('rel', 'noopener noreferrer')
    expect(links[0]).toHaveAttribute('target', '_blank')
    expect(within(panel).queryByText(/All alerts have cleared/)).not.toBeInTheDocument()
    expect(screen.getAllByText('Alert').length).toBeGreaterThan(0)
  })

  it('notes when all alerts have cleared', async () => {
    window.location.hash = '#incidents/incident-1'
    stubApi('Viewer', alertsHandler({ items: [{ ...firing, status: 'Resolved', endsAtUtc: '2026-12-10T10:30:00Z' }], allCleared: true }))
    render(<App />)
    expect(await screen.findByText('All alerts have cleared. The incident stays open until someone resolves it.')).toBeInTheDocument()
    expect(screen.getByText('Cleared')).toBeInTheDocument()
  })

  it('does not render or request alerts for Manual incidents', async () => {
    window.location.hash = '#incidents/incident-1'
    const fetchMock = stubApi('Viewer', alertsHandler({ items: [], allCleared: false }, 'Manual'))
    render(<App />)
    await screen.findByText('Payment failures')
    expect(screen.queryByRole('heading', { name: 'Alerts' })).not.toBeInTheDocument()
    expect(callsTo(fetchMock, 'GET', '/alerts')).toHaveLength(0)
  })
})

describe('incident source filter', () => {
  it('sends source=Alert to the list endpoint', async () => {
    window.location.hash = '#incidents'
    const fetchMock = stubApi('Engineer', url => url.includes('/api/incidents')
      ? json({ items: [], page: 1, pageSize: 20, total: 0 }) : undefined)
    render(<App />)
    fireEvent.change(await screen.findByRole('combobox', { name: 'Filter source' }), { target: { value: 'Alert' } })
    await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => url.toString().includes('source=Alert'))).toBe(true))
  })
})
