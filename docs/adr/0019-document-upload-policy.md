# ADR 0019: Document upload policy

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 2 — RAG MVP](../plans/phase-2-rag-mvp.md)

## Context

Uploaded documents are untrusted input. The prompt limits the MVP to
Markdown, text, and PDF and asks for type and size validation, content
hashing, and document versions.

## Options considered

- **PDF parsing:** pypdf (BSD licence, chosen) or PyMuPDF (faster and more
  complete, but AGPL-licensed).
- **Duplicates:** silently return the existing document; index it again; or
  reject with a pointer to the existing document (chosen).
- **Versions:** support content replacement now, or store a version and
  defer replacement (chosen).

## Decision

- Accept `.md`, `.txt`, and `.pdf` only, up to 10 MB.
- Check content, not just the extension: PDFs must start with the PDF
  signature and text files must be valid UTF-8. Reject encrypted PDFs. Cap
  pages and extracted text; the cap values are configuration, documented with
  the RAG service.
- Parse PDFs with pypdf. Using PyMuPDF needs a licence decision first.
- An upload with the same tenant and SHA-256 as an active document returns
  409 with the existing document's ID.
- Every document stores a version, starting at 1. Replacing a document's
  content is out of MVP scope: delete it and upload it again.

## Consequences

- Scanned PDFs without a text layer produce little or no text; OCR is out of
  scope.
- Adding file types or content replacement needs a new ADR.

## Validation

Not yet implemented. Verified by the Phase 2 upload validation tests and the
Phase 6 upload security suite.
