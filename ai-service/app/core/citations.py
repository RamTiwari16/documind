"""Citation markers `[n]` and the `citations` event (spec components 8 and 12).

The prompt numbers the retrieved chunks 1..k (`n` is the *chunk's* number, so each marker has its
own file and page). The model cites with `[n]`; this module reads the markers and maps them back
to chunks. Only chunks the answer really cited are listed, in the order of their first citation.
A marker whose number is not a retrieved chunk is not a citation (the output filter removes it).
"""

import re
from collections.abc import Iterable, Sequence
from dataclasses import dataclass

from app.core.retrieval import RetrievedChunk

# One number, or several separated by commas: [3] and [1, 2]. `\d` also matches Devanagari digits,
# which int() understands, so a Hindi answer that writes [१] still cites chunk 1.
MARKER_BODY = r"\d+(?:\s*,\s*\d+)*"
_NUMBER = re.compile(r"\d+")


@dataclass(frozen=True, slots=True)
class Citation:
    n: int
    document_id: str
    file_name: str
    page: int


def parse_marker_body(body: str) -> list[int]:
    """The numbers inside a marker body ("1, 2" -> [1, 2]), in order, duplicates kept."""
    return [int(number) for number in _NUMBER.findall(body)]


def is_marker_body(text: str) -> bool:
    return re.fullmatch(MARKER_BODY, text.strip()) is not None


def build_citations(numbers: Iterable[int], chunks: Sequence[RetrievedChunk]) -> list[Citation]:
    """The citation entries for `numbers` (in that order), skipping numbers with no chunk."""
    by_number = {chunk.n: chunk for chunk in chunks}
    citations: list[Citation] = []
    seen: set[int] = set()
    for number in numbers:
        chunk = by_number.get(number)
        if chunk is None or number in seen:
            continue
        seen.add(number)
        citations.append(Citation(number, chunk.document_id, chunk.file_name, chunk.page))
    return citations
