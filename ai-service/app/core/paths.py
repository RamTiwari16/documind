"""Turns the `storagePath` of a message into a file under the read-only files root, or refuses.

The path comes from a message on the broker. The API writes it (`{folder}/{random}.pdf`), but
the worker must not trust that: anyone who can publish to the exchange could otherwise make it
read `../../etc/passwd`. So the path must be relative, made of plain segments, and still inside
the root after symlinks are resolved.
"""

from pathlib import Path

MAX_LENGTH = 512
MAX_SEGMENTS = 8
FORBIDDEN_CHARACTERS = ("\x00", "\\", ":")


class UnsafeStoragePathError(ValueError):
    """The storage path is not a plain relative path inside the files root."""


def resolve_storage_path(root: Path, storage_path: str) -> Path:
    if not storage_path.strip() or len(storage_path) > MAX_LENGTH:
        raise UnsafeStoragePathError("The storage path is empty or too long.")
    if storage_path.startswith("/") or any(c in storage_path for c in FORBIDDEN_CHARACTERS):
        raise UnsafeStoragePathError("The storage path must be relative, with forward slashes.")

    segments = storage_path.split("/")
    if len(segments) > MAX_SEGMENTS:
        raise UnsafeStoragePathError("The storage path has too many segments.")
    for segment in segments:
        if segment in ("", ".", "..") or segment != segment.strip() or segment.endswith("."):
            raise UnsafeStoragePathError("The storage path has an empty, relative or padded part.")

    resolved_root = root.resolve()
    candidate = resolved_root.joinpath(*segments).resolve()
    if not candidate.is_relative_to(resolved_root):
        raise UnsafeStoragePathError("The storage path leaves the files root.")
    return candidate
