# ADR 0020: Chunking and retrieval defaults

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 2 — RAG MVP](../plans/phase-2-rag-mvp.md)

## Context

The prompt asks for structure-aware chunking, chunk metadata that records
heading and page, deduplicated and ranked results, and permission filters.

## Options considered

- **Fixed-size chunks.** Simple, but they split headings and procedures.
- **Structure-aware chunks with a size target (chosen).**
- **Permissions:** document-level access lists now, or tenant-wide visibility
  with a reserved field (chosen).

## Decision

- Markdown is split by heading, keeping the heading path, then by paragraph.
  Text is split by paragraph. PDF is split by page, keeping the page number,
  then by paragraph.
- Target about 800 tokens per chunk, with about 100 tokens of overlap.
- Search returns top-k 5 by default, with a maximum of 20. It over-fetches,
  drops chunks with duplicate content hashes, keeps at most 3 chunks per
  document, and returns scores as the index gives them.
- In the MVP, every document is visible to all users in its tenant. A
  `visibility` metadata field is reserved for document-level access control.
- Document text never sets metadata such as tenant or document ID.

## Consequences

- Tuning chunk size, overlap, and search parameters from evaluation results
  is not a new decision; each evaluation report records the values it used.
- Document-level permissions need a new ADR.

## Validation

Phase 2 (2026-12-10): `test_parsing_and_chunking.py` covers heading paths,
page numbers, bounded chunk sizes, and overlap that stays within a section;
`test_v1_api.py` covers deduplication, the 3-chunks-per-document cap, and the
document filter. Tokens are estimated as 4 characters each. The live
evaluation report is still to come.
