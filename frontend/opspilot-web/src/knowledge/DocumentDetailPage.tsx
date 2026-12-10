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
    setActionError(null)
    try {
      setDoc(await action())
    } catch (e) {
      setActionError(e instanceof ApiError && e.status === 404
        ? 'Document not found'
        : e instanceof Error ? e.message : 'The action failed.')
    }
  }

  function onDelete() {
    if (!doc || !window.confirm(`Delete “${doc.title}”? This removes the document and its indexed content.`)) return
    void act(() => deleteDocument(doc.id))
  }

  return (
    <section className="page" aria-labelledby="detail-title">
      <p><a href="#knowledge">← Back to knowledge</a></p>
      {error && <p role="alert" className="form-error">{error}</p>}
      {!doc && !error && <p role="status">Loading document…</p>}
      {doc && (
        <>
          <h1 id="detail-title">{doc.title}</h1>
          <p><StatusBadge status={doc.status} />{doc.status === 'Deleting' && ' Deleting…'}</p>
          {actionError && <p role="alert" className="form-error">{actionError}</p>}
          {isAdmin(role) && (
            <div className="toolbar">
              <button type="button" onClick={() => void act(() => reindexDocument(doc.id))}>Re-index</button>
              <button type="button" className="danger" onClick={onDelete}>Delete</button>
            </div>
          )}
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
        </>
      )}
    </section>
  )
}
