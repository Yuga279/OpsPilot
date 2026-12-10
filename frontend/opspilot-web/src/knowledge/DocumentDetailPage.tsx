import * as React from 'react'
import { ApiError, deleteDocument, getDocument, reindexDocument } from './api'
import { StatusBadge } from './StatusBadge'
import { usePolling } from './usePolling'
import { isAdmin, isInFlight } from './types'
import type { KnowledgeDocument, Role } from './types'

export function DocumentDetailPage({ id, role }: { id: string, role: Role }) {
  const [doc, setDoc] = React.useState<KnowledgeDocument | null>(null)
  const [error, setError] = React.useState<string | null>(null)
  const [actionError, setActionError] = React.useState<string | null>(null)
  const [actionBusy, setActionBusy] = React.useState(false)

  const load = React.useCallback(() => {
    getDocument(id)
      .then(value => { setDoc(value); setError(null) })
      .catch((e: unknown) => {
        setError(e instanceof ApiError && e.status === 404
          ? 'Document not found'
          : e instanceof Error ? e.message : 'Unable to load the document.')
      })
  }, [id])

  React.useEffect(() => { load() }, [load])
  usePolling(doc !== null && isInFlight(doc.status), load)

  async function act(action: () => Promise<KnowledgeDocument>) {
    if (actionBusy) return
    setActionError(null)
    setActionBusy(true)
    try {
      setDoc(await action())
    } catch (e) {
      setActionError(e instanceof ApiError && e.status === 404
        ? 'Document not found'
        : e instanceof Error ? e.message : 'The action failed.')
    } finally {
      setActionBusy(false)
    }
  }

  function onDelete() {
    if (!doc || !window.confirm(`Delete “${doc.title}”? This removes the document and its indexed content.`)) return
    void act(() => deleteDocument(doc.id))
  }

  return (
    <section className="page" aria-labelledby="detail-title">
      <a className="back-link" href="#knowledge">← <span>Back to knowledge</span></a>
      {error && <p role="alert" className="form-error">{error}</p>}
      {!doc && !error && <p role="status" className="loading-state"><span className="spinner" />Loading document…</p>}
      {doc && (
        <>
          <div className="page-heading">
            <div><p className="eyebrow">KNOWLEDGE BASE / DOCUMENT</p><h1 id="detail-title">{doc.title}</h1><p className="page-description">{doc.fileName}</p></div>
            <StatusBadge status={doc.status} />
          </div>
          {doc.status === 'Deleting' && <p className="inline-notice">This document is being deleted…</p>}
          {actionError && <p role="alert" className="form-error">{actionError}</p>}
          {isAdmin(role) && (
            <div className="toolbar document-actions">
              <button type="button" disabled={actionBusy} onClick={() => void act(() => reindexDocument(doc.id))}>{actionBusy ? 'Working…' : 'Re-index'}</button>
              <button type="button" className="danger" disabled={actionBusy} onClick={onDelete}>Delete</button>
            </div>
          )}
          <div className="detail-card document-detail-card">
          <div className="section-title"><h2>Document details</h2><p>Indexing, ownership, and source metadata.</p></div>
          <dl className="meta">
            <dt>File name</dt><dd>{doc.fileName}</dd>
            <dt>Content type</dt><dd>{doc.contentType}</dd>
            <dt>Size</dt><dd>{doc.sizeBytes.toLocaleString()} bytes</dd>
            <dt>SHA-256</dt><dd className="mono">{doc.sha256}</dd>
            <dt>Source</dt><dd>{doc.source ?? '—'}</dd>
            <dt>Version</dt><dd>{doc.version}</dd>
            <dt>Status</dt><dd>{doc.status}</dd>
            <dt>Failure code</dt><dd>{doc.failureCode ?? '—'}</dd>
            <dt>Failure message</dt><dd>{doc.failureMessage ?? '—'}</dd>
            <dt>Chunks</dt><dd>{doc.chunkCount}</dd>
            <dt>Embedding identity</dt><dd className="mono">{doc.embeddingIdentity ?? '—'}</dd>
            <dt>Uploaded by</dt><dd className="mono">{doc.uploadedByUserId}</dd>
            <dt>Created</dt><dd>{new Date(doc.createdAtUtc).toLocaleString()}</dd>
            <dt>Updated</dt><dd>{new Date(doc.updatedAtUtc).toLocaleString()}</dd>
            <dt>Indexed</dt><dd>{doc.indexedAtUtc ? new Date(doc.indexedAtUtc).toLocaleString() : '—'}</dd>
          </dl>
          </div>
        </>
      )}
    </section>
  )
}
