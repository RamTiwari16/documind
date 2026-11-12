import os
import uuid
from pathlib import Path

import pytest

from app.core.ids import point_id
from app.core.paths import UnsafeStoragePathError, resolve_storage_path

DOCUMENT = uuid.UUID("11111111-2222-3333-4444-555555555555")
# The id scheme is part of the stored data: changing it would orphan every point. This pins it.
NAMESPACE = uuid.UUID("6f0c1c0e-3b7a-4c3e-9d5a-2a1f6f7e9a10")


def test_a_point_id_is_a_uuid_v5_of_the_document_and_chunk_number() -> None:
    assert point_id(DOCUMENT, 7) == str(uuid.uuid5(NAMESPACE, f"{DOCUMENT}:7"))
    assert uuid.UUID(point_id(DOCUMENT, 7)).version == 5


def test_the_same_chunk_always_gets_the_same_id() -> None:
    assert point_id(DOCUMENT, 3) == point_id(DOCUMENT, 3)


def test_other_chunks_and_other_documents_get_other_ids() -> None:
    other = uuid.UUID("11111111-2222-3333-4444-555555555556")

    assert len({point_id(DOCUMENT, 0), point_id(DOCUMENT, 1), point_id(other, 0)}) == 3


def test_a_negative_chunk_number_is_refused() -> None:
    with pytest.raises(ValueError, match="chunk"):
        point_id(DOCUMENT, -1)


def test_a_relative_path_inside_the_root_is_resolved(tmp_path: Path) -> None:
    resolved = resolve_storage_path(tmp_path, "0f0e0d0c0b0a/abc123.pdf")

    assert resolved == (tmp_path / "0f0e0d0c0b0a" / "abc123.pdf").resolve()


@pytest.mark.parametrize(
    "storage_path",
    [
        "",
        " ",
        ".",
        "..",
        "../outside.pdf",
        "folder/../../outside.pdf",
        "/etc/passwd",
        "\\windows\\system32",
        "folder\\file.pdf",
        "C:/Windows/win.ini",
        "C:file.pdf",
        "folder/file\x00.pdf",
        "folder//file.pdf",
        "a/" * 100 + "file.pdf",
        "x" * 600,
    ],
)
def test_an_unsafe_storage_path_is_refused(tmp_path: Path, storage_path: str) -> None:
    with pytest.raises(UnsafeStoragePathError):
        resolve_storage_path(tmp_path, storage_path)


def test_a_symlink_that_leaves_the_root_is_refused(tmp_path: Path) -> None:
    root = tmp_path / "root"
    root.mkdir()
    outside = tmp_path / "outside"
    outside.mkdir()
    try:
        os.symlink(outside, root / "link", target_is_directory=True)
    except (OSError, NotImplementedError):
        pytest.skip("this machine cannot create symlinks")

    with pytest.raises(UnsafeStoragePathError):
        resolve_storage_path(root, "link/secret.pdf")
