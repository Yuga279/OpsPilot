"""Parse uploaded documents into normalized sections (ADR 0019, ADR 0020).

Document text is untrusted: parsing only produces text, a heading path, and a
page number. It never yields tenant, document, or permission metadata.
"""

import io
import logging
import re
import unicodedata
from dataclasses import dataclass, field

from pypdf import PdfReader
from pypdf.errors import PdfReadError

from opspilot_rag.errors import RagServiceError

SUPPORTED_CONTENT_TYPES = ("text/markdown", "text/plain", "application/pdf")
PDF_SIGNATURE = b"%PDF-"

_ATX_HEADING = re.compile(r"^(#{1,6})[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*$")
_FENCE = re.compile(r"^[ \t]{0,3}(`{3,}|~{3,})")
_CONTROL_CHARACTERS = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]")
_BLANK_RUNS = re.compile(r"\n{3,}")

# pypdf logs recoverable structure problems as warnings; keep them out of
# service logs because they can quote document content.
logging.getLogger("pypdf").setLevel(logging.ERROR)


@dataclass(frozen=True)
class Section:
    text: str
    heading_path: tuple[str, ...] = field(default_factory=tuple)
    page: int | None = None


@dataclass(frozen=True)
class ParseLimits:
    max_pdf_pages: int
    max_extracted_characters: int


def parse_document(content_type: str, data: bytes, limits: ParseLimits) -> list[Section]:
    if content_type not in SUPPORTED_CONTENT_TYPES:
        raise RagServiceError(
            415, "unsupported_content_type", f"Content type '{content_type}' is not supported."
        )
    if content_type == "application/pdf":
        sections = _parse_pdf(data, limits)
    else:
        text = normalize_text(_decode_utf8(data))
        _enforce_text_cap(len(text), limits)
        if content_type == "text/markdown":
            sections = _parse_markdown(text)
        else:
            sections = [Section(text=text)] if text.strip() else []

    sections = [section for section in sections if section.text.strip()]
    if not sections:
        raise RagServiceError(422, "no_text_extracted", "The document contains no extractable text.")
    return sections


def normalize_text(text: str) -> str:
    text = text.lstrip("﻿")
    text = unicodedata.normalize("NFC", text)
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    text = _CONTROL_CHARACTERS.sub("", text)
    text = "\n".join(line.rstrip() for line in text.split("\n"))
    text = _BLANK_RUNS.sub("\n\n", text)
    return text.strip()


def _decode_utf8(data: bytes) -> str:
    if b"\x00" in data:
        raise RagServiceError(415, "invalid_content", "Text documents must not contain NUL bytes.")
    try:
        return data.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise RagServiceError(415, "invalid_content", "Text documents must be valid UTF-8.") from error


def _enforce_text_cap(length: int, limits: ParseLimits) -> None:
    if length > limits.max_extracted_characters:
        raise RagServiceError(
            413,
            "text_too_large",
            f"Extracted text exceeds the {limits.max_extracted_characters}-character limit.",
        )


def _parse_markdown(text: str) -> list[Section]:
    sections: list[Section] = []
    stack: list[tuple[int, str]] = []
    body: list[str] = []
    fence: str | None = None

    def flush() -> None:
        content = "\n".join(body).strip()
        if content:
            sections.append(Section(text=content, heading_path=tuple(title for _, title in stack)))
        body.clear()

    for line in text.split("\n"):
        fence_match = _FENCE.match(line)
        if fence_match:
            marker = fence_match.group(1)
            if fence is None:
                fence = marker[0] * 3
            elif marker.startswith(fence):
                fence = None
            body.append(line)
            continue
        heading = _ATX_HEADING.match(line) if fence is None else None
        if heading:
            flush()
            level = len(heading.group(1))
            title = heading.group(2).strip()
            while stack and stack[-1][0] >= level:
                stack.pop()
            stack.append((level, title))
            continue
        body.append(line)
    flush()
    return sections


def _parse_pdf(data: bytes, limits: ParseLimits) -> list[Section]:
    if not data.startswith(PDF_SIGNATURE):
        raise RagServiceError(415, "invalid_content", "The file does not have a PDF signature.")
    try:
        reader = PdfReader(io.BytesIO(data), strict=False)
        if reader.is_encrypted:
            raise RagServiceError(422, "encrypted_pdf", "Encrypted PDFs are not supported.")
        page_count = len(reader.pages)
    except RagServiceError:
        raise
    except (PdfReadError, ValueError, KeyError, TypeError, OSError) as error:
        raise RagServiceError(422, "malformed_pdf", "The PDF could not be read.") from error

    if page_count > limits.max_pdf_pages:
        raise RagServiceError(
            413, "too_many_pages", f"The PDF has more than {limits.max_pdf_pages} pages."
        )

    sections: list[Section] = []
    total_characters = 0
    for page_number in range(1, page_count + 1):
        try:
            raw = reader.pages[page_number - 1].extract_text() or ""
        except Exception as error:  # pypdf raises many types on damaged content streams.
            raise RagServiceError(422, "malformed_pdf", "The PDF could not be read.") from error
        text = normalize_text(raw)
        total_characters += len(text)
        _enforce_text_cap(total_characters, limits)
        if text:
            sections.append(Section(text=text, page=page_number))
    return sections
