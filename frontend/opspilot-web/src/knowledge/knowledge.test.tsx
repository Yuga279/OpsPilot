import '@testing-library/jest-dom/vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { KnowledgePage } from './KnowledgePage'
import { DocumentDetailPage } from './DocumentDetailPage'
import { SearchPage } from './SearchPage'
import type { KnowledgeDocument } from './types'

const doc: KnowledgeDocument = {
  id: 'doc-1',
  title: 'Pool exhaustion',
  fileName: 'pool.md',
  contentType: 'text/markdown',
  sizeBytes: 5120,
  sha256: 'abc',
  source: 'runbooks',
  version: 1,
  status: 'Indexed',
  failureCode: null,
  failureMessage: null,
  chunkCount: 7,
  embeddingIdentity: 'gemini/x/768/v1',
  uploadedByUserId: 'user-1',
  createdAtUtc: '2026-12-10T09:00:00+00:00',
  updatedAtUtc: '2026-12-10T09:00:04+00:00',
  indexedAtUtc: '2026-12-10T09:00:04+00:00',
}

function json(status: number, body: unknown) {
  return { ok: status >= 200 && status < 300, status, json: () => Promise.resolve(body) }
}

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.useRealTimers()
})

function chooseFile(file: File) {
  fireEvent.change(screen.getByLabelText(/^File/), { target: { files: [file] } })
  fireEvent.click(screen.getByRole('button', { name: 'Upload document' }))
}

describe('upload', () => {
  const listResponse = json(200, { items: [], page: 1, pageSize: 25, totalCount: 0 })

  it('rejects a wrong extension without calling the upload endpoint', async () => {
    const fetchMock = vi.fn().mockResolvedValue(listResponse)
    vi.stubGlobal('fetch', fetchMock)
    render(<KnowledgePage role="Engineer" />)
    await screen.findByText('No documents found.')
    fetchMock.mockClear()
    chooseFile(new File(['x'], 'evil.exe'))
    expect(await screen.findByRole('alert')).toHaveTextContent('Unsupported file type')
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('rejects an oversize file without calling the upload endpoint', async () => {
    const fetchMock = vi.fn().mockResolvedValue(listResponse)
    vi.stubGlobal('fetch', fetchMock)
    render(<KnowledgePage role="Engineer" />)
    await screen.findByText('No documents found.')
    fetchMock.mockClear()
    const big = new File(['x'], 'big.pdf')
    Object.defineProperty(big, 'size', { value: 10 * 1024 * 1024 + 1 })
    chooseFile(big)
    expect(await screen.findByRole('alert')).toHaveTextContent('10 MB')
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('shows a duplicate message with a link to the existing document', async () => {
    const fetchMock = vi.fn()
      .mockResolvedValueOnce(listResponse)
      .mockResolvedValueOnce(json(409, { title: 'Duplicate', existingDocumentId: 'doc-9' }))
    vi.stubGlobal('fetch', fetchMock)
    render(<KnowledgePage role="Engineer" />)
    await screen.findByText('No documents found.')
    chooseFile(new File(['hello'], 'a.md'))
    expect(await screen.findByText(/already been uploaded/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'View existing document' })).toHaveAttribute('href', '#knowledge/doc-9')
    expect(fetchMock.mock.calls[1][1]).toMatchObject({ method: 'POST', credentials: 'include' })
  })
})

describe('document list', () => {
  it('renders status badges and hides admin actions and upload for a Viewer', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(json(200, {
      items: [doc, { ...doc, id: 'doc-2', title: 'Broken', status: 'Failed', failureCode: 'EMBED_FAIL', failureMessage: 'boom' }],
      page: 1, pageSize: 25, totalCount: 2,
    })))
    render(<KnowledgePage role="Viewer" />)
    expect(await screen.findByText('Indexed', { selector: '.badge' })).toBeInTheDocument()
    expect(screen.getByText('Failed', { selector: '.badge' })).toBeInTheDocument()
    expect(screen.getByText(/EMBED_FAIL/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Re-index all' })).not.toBeInTheDocument()
    expect(screen.queryByRole('form', { name: 'Upload document' })).not.toBeInTheDocument()
  })

  it('polls while a document is pending and stops afterwards', async () => {
    vi.useFakeTimers()
    const pending = json(200, { items: [{ ...doc, status: 'Pending' }], page: 1, pageSize: 25, totalCount: 1 })
    const done = json(200, { items: [doc], page: 1, pageSize: 25, totalCount: 1 })
    const fetchMock = vi.fn().mockResolvedValueOnce(pending).mockResolvedValue(done)
    vi.stubGlobal('fetch', fetchMock)
    render(<KnowledgePage role="Viewer" />)
    await act(() => vi.advanceTimersByTimeAsync(0))
    expect(fetchMock).toHaveBeenCalledTimes(1)
    await act(() => vi.advanceTimersByTimeAsync(3000))
    expect(fetchMock).toHaveBeenCalledTimes(2)
    await act(() => vi.advanceTimersByTimeAsync(9000))
    expect(fetchMock).toHaveBeenCalledTimes(2)
  })
})

describe('document detail', () => {
  it('shows Delete and Re-index to an Admin only', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(json(200, doc)))
    const { unmount } = render(<DocumentDetailPage id="doc-1" role="Admin" />)
    expect(await screen.findByRole('button', { name: 'Delete' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Re-index' })).toBeInTheDocument()
    unmount()
    render(<DocumentDetailPage id="doc-1" role="Engineer" />)
    await screen.findByText('Pool exhaustion')
    expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument()
  })

  it('shows Document not found on 404', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(json(404, { title: 'Not Found' })))
    render(<DocumentDetailPage id="nope" role="Viewer" />)
    expect(await screen.findByRole('alert')).toHaveTextContent('Document not found')
  })
})

describe('search', () => {
  function ask() {
    fireEvent.change(screen.getByLabelText('What do you need help with?'), { target: { value: 'pool?' } })
    fireEvent.click(screen.getByRole('button', { name: 'Search runbooks' }))
  }

  it('renders a result with heading, page and score', async () => {
    const fetchMock = vi.fn().mockResolvedValue(json(200, {
      embeddingIdentity: 'x',
      results: [{
        chunkId: 'c1', documentId: 'doc-1', documentTitle: 'Pool exhaustion', version: 1, chunkIndex: 0,
        headingPath: 'Pool > Diagnosis', page: 3, score: 0.83, text: 'Check the pool metrics',
      }],
    }))
    vi.stubGlobal('fetch', fetchMock)
    render(<SearchPage />)
    ask()
    expect(await screen.findByRole('link', { name: 'Pool exhaustion' })).toHaveAttribute('href', '#knowledge/doc-1')
    expect(screen.getByText('Pool > Diagnosis')).toBeInTheDocument()
    expect(screen.getByText('Page 3')).toBeInTheDocument()
    expect(screen.getByText('Score 0.830')).toBeInTheDocument()
    expect(screen.getByText('Check the pool metrics')).toBeInTheDocument()
    expect(JSON.parse(fetchMock.mock.calls[0][1].body)).toEqual({ query: 'pool?', topK: 5 })
  })

  it('handles 429', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(json(429, { title: 'Too Many Requests' })))
    render(<SearchPage />)
    ask()
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Too many searches, try again shortly'))
  })

  const hit = (id: string, score: number | null, text = 'passage text') => ({
    chunkId: id, documentId: `doc-${id}`, documentTitle: `Doc ${id}`, version: 1, chunkIndex: 0,
    headingPath: null, page: null, score, text,
  })

  it('collapses lower-relevance passages behind a toggle', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(json(200, {
      embeddingIdentity: 'x',
      results: [hit('a', 0.86), hit('b', 0.84), hit('c', 0.55)],
    })))
    render(<SearchPage />)
    ask()
    expect(await screen.findByRole('link', { name: 'Doc a' })).toBeInTheDocument()
    expect(screen.getByText('2 results')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Doc c' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Show 1 lower-relevance passage' }))
    expect(screen.getByRole('link', { name: 'Doc c' })).toBeInTheDocument()
  })

  it('shows the closest passages with a notice when nothing is a strong match', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(json(200, { embeddingIdentity: 'x', results: [hit('a', 0.6), hit('b', 0.55)] })))
    render(<SearchPage />)
    ask()
    expect(await screen.findByText('Closest passages')).toBeInTheDocument()
    expect(screen.getByText(/No strong matches/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Doc b' })).toBeInTheDocument()
  })

  it('collapses long passages with Show more', async () => {
    const long = `${'x'.repeat(650)}END`
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(json(200, { embeddingIdentity: 'x', results: [hit('a', 0.9, long)] })))
    render(<SearchPage />)
    ask()
    const toggle = await screen.findByRole('button', { name: 'Show more' })
    expect(screen.queryByText(/END$/)).not.toBeInTheDocument()
    fireEvent.click(toggle)
    expect(screen.getByText(/END$/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Show less' })).toHaveAttribute('aria-expanded', 'true')
  })
})
