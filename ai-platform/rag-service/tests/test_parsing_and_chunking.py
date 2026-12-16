import pytest
import time

from pdf_fixtures import make_encrypted_pdf, make_flate_bomb_pdf, make_pdf

from opspilot_rag.chunking import HEADING_SEPARATOR, chunk_sections, estimate_tokens
from opspilot_rag.errors import RagServiceError
from opspilot_rag.parsing import ParseLimits, Section, normalize_text, parse_document

LIMITS = ParseLimits(max_pdf_pages=10, max_extracted_characters=100_000)

MARKDOWN = """# Payment API pool exhaustion

Intro paragraph about the runbook.

## Diagnosis

Check the pool metrics first.

### Check pool metrics

Active connections stay at the maximum.

```bash
# not a heading inside a code fence
kubectl get pods
```

## Mitigation

Roll back the deployment.
"""


def error_code(callable_, *args) -> str:
    with pytest.raises(RagServiceError) as raised:
        callable_(*args)
    return raised.value.code


def test_markdown_is_split_by_heading_and_keeps_the_heading_path() -> None:
    sections = parse_document("text/markdown", MARKDOWN.encode(), LIMITS)

    paths = [section.heading_path for section in sections]
    assert paths == [
        ("Payment API pool exhaustion",),
        ("Payment API pool exhaustion", "Diagnosis"),
        ("Payment API pool exhaustion", "Diagnosis", "Check pool metrics"),
        ("Payment API pool exhaustion", "Mitigation"),
    ]
    assert "# not a heading inside a code fence" in sections[2].text
    assert all(section.page is None for section in sections)


def test_text_is_one_section_and_is_normalized() -> None:
    sections = parse_document("text/plain", "﻿Line one  \r\n\r\n\r\n\r\nLine two\x07".encode(), LIMITS)

    assert sections == [Section(text="Line one\n\nLine two")]


@pytest.mark.parametrize(
    ("data", "code"),
    [
        (b"\xff\xfe invalid utf-8", "invalid_content"),
        (b"text with a \x00 byte", "invalid_content"),
        (b"   \n\n  ", "no_text_extracted"),
    ],
)
def test_invalid_text_is_rejected(data: bytes, code: str) -> None:
    assert error_code(parse_document, "text/plain", data, LIMITS) == code


def test_unsupported_content_type_is_rejected() -> None:
    assert error_code(parse_document, "text/html", b"<p>x</p>", LIMITS) == "unsupported_content_type"


def test_text_cap_is_enforced() -> None:
    limits = ParseLimits(max_pdf_pages=10, max_extracted_characters=10)

    assert error_code(parse_document, "text/plain", b"x" * 11, limits) == "text_too_large"


def test_pdf_is_split_by_page_and_keeps_page_numbers() -> None:
    data = make_pdf(["Page one restart steps", "", "Page three rollback steps"])

    sections = parse_document("application/pdf", data, LIMITS)

    assert [(section.page, section.text) for section in sections] == [
        (1, "Page one restart steps"),
        (3, "Page three rollback steps"),
    ]


def test_encrypted_pdf_is_rejected() -> None:
    data = make_encrypted_pdf(["secret runbook"])

    assert error_code(parse_document, "application/pdf", data, LIMITS) == "encrypted_pdf"


@pytest.mark.parametrize(
    ("data", "code"),
    [
        (b"not a pdf at all", "invalid_content"),
        (b"%PDF-1.4\n garbage without objects", "malformed_pdf"),
    ],
)
def test_malformed_pdf_is_rejected(data: bytes, code: str) -> None:
    assert error_code(parse_document, "application/pdf", data, LIMITS) == code


def test_pdf_page_cap_is_enforced() -> None:
    limits = ParseLimits(max_pdf_pages=1, max_extracted_characters=100_000)

    assert error_code(parse_document, "application/pdf", make_pdf(["a", "b"]), limits) == "too_many_pages"


@pytest.mark.parametrize("inflated_mb", [100, 400])
def test_a_flate_bomb_pdf_is_rejected_without_inflating_it(inflated_mb: int) -> None:
    # A valid signature and structure, a few hundred KB on the wire, far more once inflated. pypdf stops a flate
    # stream at 75 MB of output, so the page is refused as malformed instead of being expanded and chunked.
    data = make_flate_bomb_pdf(inflated_mb * 1_048_576)
    assert len(data) < 2_000_000

    started = time.monotonic()
    code = error_code(parse_document, "application/pdf", data, ParseLimits(10, 100_000))

    assert code in {"malformed_pdf", "text_too_large"}
    assert time.monotonic() - started < 60


def test_pdf_without_text_reports_no_text() -> None:
    assert error_code(parse_document, "application/pdf", make_pdf(["", ""]), LIMITS) == "no_text_extracted"


def test_chunks_keep_heading_and_page_and_have_sequential_indexes() -> None:
    sections = [
        Section(text="Short diagnosis.", heading_path=("Runbook", "Diagnosis")),
        Section(text="Page text.", page=2),
    ]

    chunks = chunk_sections(sections, target_tokens=800, overlap_tokens=100)

    assert [chunk.index for chunk in chunks] == [0, 1]
    assert chunks[0].heading_path == f"Runbook{HEADING_SEPARATOR}Diagnosis"
    assert chunks[0].page is None
    assert chunks[1].heading_path is None
    assert chunks[1].page == 2


def test_chunk_sizes_are_bounded_and_overlap_stays_within_a_section() -> None:
    paragraphs = [f"Paragraph {number} " + "word " * 60 for number in range(40)]
    sections = [
        Section(text="\n\n".join(paragraphs), heading_path=("Long",)),
        Section(text="Other section text.", heading_path=("Other",)),
    ]

    chunks = chunk_sections(sections, target_tokens=200, overlap_tokens=40)

    long_chunks = [chunk for chunk in chunks if chunk.heading_path == "Long"]
    assert len(long_chunks) > 5
    assert all(chunk.token_count <= 200 + 40 for chunk in long_chunks)
    # Consecutive chunks share overlapping text from the end of the previous chunk.
    for previous, current in zip(long_chunks, long_chunks[1:]):
        assert previous.text[-40:].split()[-1] in current.text[:400]
    assert chunks[-1].heading_path == "Other"
    assert "Paragraph" not in chunks[-1].text


def test_an_oversized_paragraph_is_split_into_bounded_chunks() -> None:
    sentence = "This is one long sentence about connection pools. "
    sections = [Section(text=sentence * 200)]

    chunks = chunk_sections(sections, target_tokens=100, overlap_tokens=10)

    assert len(chunks) > 10
    assert all(chunk.token_count <= 110 for chunk in chunks)


def test_an_unbroken_token_longer_than_a_chunk_is_split() -> None:
    chunks = chunk_sections([Section(text="x" * 5000)], target_tokens=100, overlap_tokens=0)

    assert all(len(chunk.text) <= 400 for chunk in chunks)
    assert "".join(chunk.text for chunk in chunks) == "x" * 5000


def test_content_hash_is_stable_and_identical_text_hashes_the_same() -> None:
    sections = [Section(text="Same text."), Section(text="Same text.", page=2)]

    first, second = chunk_sections(sections, 800, 100)

    assert first.content_hash == second.content_hash
    assert len(first.content_hash) == 64


def test_estimate_tokens_and_normalize() -> None:
    assert estimate_tokens("abcd" * 10) == 10
    assert normalize_text("a\r\nb\n\n\n\nc") == "a\nb\n\nc"


def test_a_heading_ending_in_a_hash_keeps_it_but_a_closing_sequence_is_dropped() -> None:
    sections = parse_document(
        "text/markdown", b"## Tune C#\n\nbody\n\n## Closed ##\n\nmore\n", ParseLimits(10, 10_000)
    )

    assert [section.heading_path for section in sections] == [("Tune C#",), ("Closed",)]


def test_an_oversized_paragraph_split_by_line_keeps_its_line_breaks() -> None:
    lines = [f"kubectl rollout undo deployment/payment-api-{index} --namespace=prod" for index in range(120)]
    chunks = chunk_sections([Section("\n".join(lines), (), None)], target_tokens=200, overlap_tokens=0)

    assert len(chunks) > 1
    for chunk in chunks:
        assert "\n" in chunk.text
        assert all(line in lines for line in chunk.text.split("\n"))
