"""Runs the PDF parser in a child process with a hard wall-clock limit.

Why: pypdf's text extraction is superlinear in the text of a page and cannot be interrupted from
inside the process. A 3 KB file measured two and a half minutes; a 140 KB file of 30 pages sharing
one huge stream, five. The worker takes one message at a time, so one such upload would stop
ingestion for everybody, and a thread cannot be killed. A child process can: on timeout it is killed
and the document fails with `Pdf.TooComplex` (permanent: the same bytes would take as long again).

The child gets a minimal environment (no keys, no broker login) and, on Linux, a memory cap; it
needs no network and no file access, because the bytes arrive on stdin."""

import json
import os
import subprocess
import sys
from pathlib import Path

from app.core.chunking import PageText
from app.core.errors import MESSAGES, PermanentIngestionError, TransientIngestionError
from app.core.text import scrub_surrogates

# Where `app` can be imported from (the folder that contains the `app` package).
_PROJECT_ROOT = Path(__file__).resolve().parents[3]
# The only variables the child keeps: enough to start Python, nothing that identifies a service or
# holds a secret.
_SAFE_ENVIRONMENT = ("PATH", "SYSTEMROOT", "LANG", "LC_ALL", "VIRTUAL_ENV", "TMPDIR", "TEMP", "TMP")


def default_command() -> list[str]:
    return [sys.executable, "-E", "-m", "app.adapters.extraction.child"]


class SandboxedExtractor:
    def __init__(
        self,
        *,
        max_pages: int,
        max_chars: int,
        timeout_seconds: float,
        memory_limit_mb: int = 0,
        command: list[str] | None = None,
    ) -> None:
        self._arguments = [str(max_pages), str(max_chars), str(memory_limit_mb)]
        self._timeout = timeout_seconds
        self._command = command or default_command()

    def extract(self, data: bytes) -> list[PageText]:
        environment = {key: os.environ[key] for key in _SAFE_ENVIRONMENT if key in os.environ}
        try:
            completed = subprocess.run(  # noqa: S603 - a fixed command, no shell, no user input in argv
                [*self._command, *self._arguments],
                input=data,
                capture_output=True,
                timeout=self._timeout,
                check=False,
                cwd=_PROJECT_ROOT,
                env=environment,
            )
        except subprocess.TimeoutExpired:  # subprocess.run kills the child before it raises
            raise PermanentIngestionError("Pdf.TooComplex") from None
        except OSError as exc:  # the parser could not even be started: not the file's fault
            raise TransientIngestionError("Unexpected") from exc

        if completed.returncode != 0:
            # Killed by the memory cap, crashed in a C extension, ...: the same bytes will do it
            # again.
            raise PermanentIngestionError("Pdf.Unreadable")
        return _parse(completed.stdout)


def _parse(output: bytes) -> list[PageText]:
    try:
        result = json.loads(output)
        if isinstance(result, dict) and "error" in result:
            # Only codes this worker defines: whatever the child says, nothing else reaches the
            # API's database.
            code = result["error"]
            raise PermanentIngestionError(code if code in MESSAGES else "Pdf.Unreadable")
        return [
            PageText(int(number), scrub_surrogates(str(text))) for number, text in result["pages"]
        ]
    except PermanentIngestionError:
        raise
    except (ValueError, KeyError, TypeError):
        raise PermanentIngestionError("Pdf.Unreadable") from None
