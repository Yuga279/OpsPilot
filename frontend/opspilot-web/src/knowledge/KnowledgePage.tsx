import * as React from 'react'
import { ApiError, listDocuments, reindexAll, uploadDocument, uploadErrorMessage, validateUpload } from './api'
import { StatusBadge } from './StatusBadge'
import { usePolling } from './usePolling'
import { canUpload, documentStatuses, isAdmin, isInFlight } from './types'
import type { KnowledgeDocumentPage, Role } from './types'
import { formatDateTime, formatRelative } from '../format'

function UploadForm({ onUploaded }: { onUploaded: () => void }) {
  const [file, setFile] = React.useState<File | null>(null)
  const [title, setTitle] = React.useState('')
  const [source, setSource] = React.useState('')
  const [busy, setBusy] = React.useState(false)
  const [error, setError] = React.useState<string | null>(null)
  const [existingId, setExistingId] = React.useState<string | null>(null)
  const [success, setSuccess] = React.useState<{ id: string, title: string } | null>(null)

  async function submit(event: React.FormEvent) {
    event.preventDefault()
    if (busy) return
    setError(null)
    setExistingId(null)
    setSuccess(null)
    if (!file) { setError('Choose a file to upload.'); return }
    const problem = validateUpload(file)
    if (problem) { setError(problem); return }
    setBusy(true)
    try {
      const created = await uploadDocument(file, title, source)
      setSuccess({ id: created.id, title: created.title })
      setFile(null); setTitle(''); setSource('')
      ;(event.target as HTMLFormElement).reset()
      onUploaded()
    } catch (e) {
      if (e instanceof ApiError && e.status === 409) {
        setError('This file has already been uploaded.')
        setExistingId(e.existingDocumentId)
      } else {
        setError(uploadErrorMessage(e))
      }
    } finally {
      setBusy(false)
    }
  }

  return (
    <form className="panel upload-form" onSubmit={e => void submit(e)} aria-label="Upload document">
      <h2>Upload a document</h2>
      <label>File (.md, .txt, .pdf, up to 10 MB)
        <input type="file" accept=".md,.txt,.pdf" onChange={e => setFile(e.target.files?.[0] ?? null)} />
      </label>
      <label>Title (optional)
        <input type="text" maxLength={300} value={title} onChange={e => setTitle(e.target.value)} />
      </label>
      <label>Source (optional)
        <input type="text" maxLength={200} value={source} onChange={e => setSource(e.target.value)} />
      </label>
      <button className="primary-button" type="submit" disabled={busy}>{busy ? 'Uploading…' : 'Upload document'}</button>
      {error && (
        <p role="alert" className="form-error">
          {error}{existingId && <> <a href={`#knowledge/${existingId}`}>View existing document</a></>}
        </p>
      )}
      {success && (
        <p role="status" className="form-success">
          Uploaded “{success.title}”. <a href={`#knowledge/${success.id}`}>View document</a>
        </p>
      )}
    </form>
  )
}

export function KnowledgePage({ role }: { role: Role }) {
  const [status, setStatus] = React.useState('')
  const [page, setPage] = React.useState(1)
  const [data, setData] = React.useState<KnowledgeDocumentPage | null>(null)
  const [error, setError] = React.useState<string | null>(null)
  const [notice, setNotice] = React.useState<string | null>(null)
  const [reindexing, setReindexing] = React.useState(false)

  const load = React.useCallback(() => {
    listDocuments(status, page, 25)
      .then(value => { setData(value); setError(null) })
      .catch((e: unknown) => setError(e instanceof Error ? e.message : 'Unable to load documents.'))
  }, [status, page])

  React.useEffect(() => { load() }, [load])
  usePolling(data?.items.some(d => isInFlight(d.status)) ?? false, load)

  async function onReindexAll() {
    if (reindexing) return
    setNotice(null)
    setReindexing(true)
    try {
      const result = await reindexAll()
      setNotice(`Queued ${result.queued} document(s) for re-indexing.`)
      load()
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Re-index all failed.')
    } finally {
      setReindexing(false)
    }
  }

  const totalPages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1

  return (
    <section className="page" aria-labelledby="knowledge-title">
      <div className="page-heading">
        <div><p className="eyebrow">KNOWLEDGE BASE</p><h1 id="knowledge-title">Knowledge</h1><p className="page-description">Manage runbooks and operational documents used to investigate incidents.</p></div>
        {data && <div className="page-stat"><strong>{data.totalCount}</strong><span>documents</span></div>}
      </div>
      {canUpload(role) && <UploadForm onUploaded={() => { setPage(1); load() }} />}

      <div className="toolbar document-toolbar">
        <label>Status
          <select value={status} onChange={e => { setStatus(e.target.value); setPage(1) }}>
            <option value="">All</option>
            {documentStatuses.map(s => <option key={s} value={s}>{s}</option>)}
          </select>
        </label>
        {isAdmin(role) && <button type="button" disabled={reindexing} onClick={() => void onReindexAll()}>{reindexing ? 'Queueing…' : 'Re-index all'}</button>}
      </div>

      {notice && <p role="status" className="inline-success">{notice}</p>}
      {error && <div role="alert" className="inline-alert"><span>{error}</span><button type="button" className="text-button" onClick={load}>Try again</button></div>}
      {!data && !error && <p role="status" className="loading-state"><span className="spinner" />Loading documents…</p>}
      {data && data.items.length === 0 && (
        <div className="empty-state" role="status">
          <span className="empty-icon" aria-hidden="true">⇪</span>
          <strong>No documents found.</strong>
          <p>{status ? 'No documents have this status. Choose another status to see more.' : canUpload(role) ? 'Upload a runbook above to start building your knowledge base.' : 'Runbooks uploaded by your team will appear here.'}</p>
        </div>
      )}
      {data && data.items.length > 0 && (
        <div className="doc-table-wrap">
          <table className="doc-table">
            <thead>
              <tr><th>Title</th><th>File</th><th>Status</th><th>Chunks</th><th>Updated</th></tr>
            </thead>
            <tbody>
              {data.items.map(d => (
                <tr key={d.id}>
                  <td data-label="Title"><a href={`#knowledge/${d.id}`}>{d.title}</a></td>
                  <td data-label="File">{d.fileName}</td>
                  <td data-label="Status">
                  <StatusBadge status={d.status} />
                  {d.status === 'Failed' && (
                    <div className="failure">{d.failureCode}{d.failureMessage ? `: ${d.failureMessage}` : ''}</div>
                  )}
                  </td>
                  <td data-label="Chunks">{d.chunkCount}</td>
                  <td data-label="Updated"><time dateTime={d.updatedAtUtc} title={formatDateTime(d.updatedAtUtc)}>{formatRelative(d.updatedAtUtc)}</time></td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {data && totalPages > 1 && (
        <nav className="pager" aria-label="Document pages">
          <button type="button" disabled={data.page <= 1} onClick={() => setPage(data.page - 1)}>Previous</button>
          <span>Page {data.page} of {totalPages} ({data.totalCount} documents)</span>
          <button type="button" disabled={data.page >= totalPages} onClick={() => setPage(data.page + 1)}>Next</button>
        </nav>
      )}
    </section>
  )
}
