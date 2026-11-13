"""The child process of `SandboxedExtractor`: reads one PDF from stdin, writes the pages as JSON to
stdout.

Run as `python -m app.adapters.extraction.child MAX_PAGES MAX_CHARS MEMORY_LIMIT_MB`. It runs with a
nearly empty environment (no keys), a memory cap where the platform has one, and the parent kills it
when it takes too long: pypdf can need minutes for a few kilobytes of hostile PDF, and nothing
inside the process can stop that. Output is `{"pages": [[number, text], ...]}` or `{"error":
"<code>"}`; any other exit means the parser crashed."""

import json
import sys
from typing import Any

from app.adapters.extraction.pypdf_extractor import PypdfExtractor
from app.core.errors import IngestionError, PermanentIngestionError


def _limit_memory(megabytes: int) -> None:
    if megabytes <= 0:
        return
    try:
        import resource  # POSIX only
    except ImportError:
        return
    limit = megabytes * 1024 * 1024
    posix: Any = resource  # RLIMIT_AS and setrlimit are not defined on every platform mypy checks
    posix.setrlimit(posix.RLIMIT_AS, (limit, limit))


def main(argv: list[str]) -> int:
    max_pages, max_chars, memory_mb = (int(value) for value in argv[1:4])
    _limit_memory(memory_mb)
    data = sys.stdin.buffer.read()
    try:
        pages = PypdfExtractor(max_pages=max_pages, max_chars=max_chars).extract(data)
        result: dict[str, object] = {"pages": [[page.number, page.text] for page in pages]}
    except MemoryError:
        result = {"error": "Pdf.TooComplex"}
    except PermanentIngestionError as error:
        result = {"error": error.code}
    except IngestionError:
        return 3
    # ASCII only (every non-ASCII character becomes a \uXXXX escape), written as bytes: the text
    # encoding of a pipe depends on the platform (cp1252 on Windows cannot carry Hindi) and no
    # UTF-8 can carry a lone surrogate.
    sys.stdout.buffer.write(json.dumps(result).encode("ascii"))
    sys.stdout.flush()
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
