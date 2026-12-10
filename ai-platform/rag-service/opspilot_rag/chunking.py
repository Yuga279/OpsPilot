"""Structure-aware chunking (ADR 0020).

Sections arrive already split by heading (Markdown) or page (PDF). Each
section is split by paragraph, and oversized paragraphs by sentence and then
by words, and the pieces are packed to about the target size. Overlap is
carried only within a section, so a chunk never mixes headings or pages.
"""

import hashlib
import math
import re
from dataclasses import dataclass

from opspilot_rag.parsing import Section

HEADING_SEPARATOR = " > "

_PARAGRAPH_BREAK = re.compile(r"\n\s*\n")
_SENTENCE_BREAK = re.compile(r"(?<=[.!?])[ \t]+")
_PARAGRAPH_SEPARATOR = "\n\n"


@dataclass(frozen=True)
class Chunk:
    index: int
    text: str
    heading_path: str | None
    page: int | None
    content_hash: str
    token_count: int


@dataclass(frozen=True)
class _Piece:
    text: str
    separator: str  # joins this piece to the previous one in the same chunk


def estimate_tokens(text: str) -> int:
    """Approximate tokens as four characters each; consistent across providers."""
    return max(1, math.ceil(len(text) / 4))


def chunk_sections(
    sections: list[Section], target_tokens: int, overlap_tokens: int
) -> list[Chunk]:
    if target_tokens <= 0:
        raise ValueError("target_tokens must be positive.")
    overlap_tokens = max(0, min(overlap_tokens, target_tokens // 2))

    chunks: list[Chunk] = []
    for section in sections:
        heading = HEADING_SEPARATOR.join(section.heading_path) or None
        for text in _chunk_section(section.text, target_tokens, overlap_tokens):
            chunks.append(
                Chunk(
                    index=len(chunks),
                    text=text,
                    heading_path=heading,
                    page=section.page,
                    content_hash=hashlib.sha256(text.encode("utf-8")).hexdigest(),
                    token_count=estimate_tokens(text),
                )
            )
    return chunks


def _chunk_section(text: str, target: int, overlap: int) -> list[str]:
    pieces = _split_pieces(text, target)
    results: list[str] = []
    current: list[_Piece] = []
    current_tokens = 0
    fresh_tokens = 0  # tokens added since the last emitted chunk (excludes overlap)

    for piece in pieces:
        piece_tokens = estimate_tokens(piece.text)
        if current and current_tokens + piece_tokens > target and fresh_tokens > 0:
            results.append(_join(current))
            current = _overlap_tail(current, overlap)
            current_tokens = sum(estimate_tokens(item.text) for item in current)
            fresh_tokens = 0
        current.append(piece)
        current_tokens += piece_tokens
        fresh_tokens += piece_tokens

    if current and fresh_tokens > 0:
        results.append(_join(current))
    return [result for result in results if result.strip()]


def _split_pieces(text: str, target: int) -> list[_Piece]:
    max_characters = target * 4
    pieces: list[_Piece] = []
    for paragraph in _PARAGRAPH_BREAK.split(text):
        paragraph = paragraph.strip()
        if not paragraph:
            continue
        if estimate_tokens(paragraph) <= target:
            pieces.append(_Piece(paragraph, _PARAGRAPH_SEPARATOR))
            continue
        # Split an oversized paragraph by line, then by sentence, keeping how the pieces were
        # joined so line breaks (command lists, code) survive in the stored chunk text.
        separator = _PARAGRAPH_SEPARATOR
        for line in paragraph.split("\n"):
            line = line.rstrip()
            if not line.strip():
                continue
            for sentence in _SENTENCE_BREAK.split(line):
                if not sentence.strip():
                    continue
                for window in _split_words(sentence, max_characters):
                    pieces.append(_Piece(window, separator))
                    separator = " "
            separator = "\n"
    return pieces


def _split_words(text: str, max_characters: int) -> list[str]:
    if len(text) <= max_characters:
        return [text]
    windows: list[str] = []
    current = ""
    for word in text.split():
        while len(word) > max_characters:  # a single unbroken token longer than a chunk
            if current:
                windows.append(current)
                current = ""
            windows.append(word[:max_characters])
            word = word[max_characters:]
        candidate = f"{current} {word}" if current else word
        if len(candidate) > max_characters:
            windows.append(current)
            current = word
        else:
            current = candidate
    if current:
        windows.append(current)
    return windows


def _overlap_tail(pieces: list[_Piece], overlap: int) -> list[_Piece]:
    if overlap <= 0:
        return []
    tail: list[_Piece] = []
    tokens = 0
    for piece in reversed(pieces):
        piece_tokens = estimate_tokens(piece.text)
        if tokens + piece_tokens > overlap:
            if not tail:
                # Keep the end of the last piece, starting at a word boundary.
                characters = overlap * 4
                fragment = piece.text[-characters:]
                space = fragment.find(" ")
                if 0 <= space < len(fragment) - 1:
                    fragment = fragment[space + 1 :]
                tail.append(_Piece(fragment, _PARAGRAPH_SEPARATOR))
            break
        tail.append(piece)
        tokens += piece_tokens
    tail.reverse()
    if tail:
        tail[0] = _Piece(tail[0].text, _PARAGRAPH_SEPARATOR)
    return tail


def _join(pieces: list[_Piece]) -> str:
    parts: list[str] = []
    for piece in pieces:
        if parts:
            parts.append(piece.separator)
        parts.append(piece.text)
    return "".join(parts).strip()
