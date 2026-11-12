"""Qdrant point ids (spec 4.5: UUIDv5 of the document id and the chunk number).

A deterministic id makes ingestion idempotent: a redelivered message, or a reprocess, writes the
same points again instead of adding duplicates. The namespace is part of the stored data;
changing it would orphan every existing point.
"""

import uuid

POINT_NAMESPACE = uuid.UUID("6f0c1c0e-3b7a-4c3e-9d5a-2a1f6f7e9a10")


def point_id(document_id: uuid.UUID, chunk_no: int) -> str:
    if chunk_no < 0:
        raise ValueError("A chunk number cannot be negative.")
    return str(uuid.uuid5(POINT_NAMESPACE, f"{document_id}:{chunk_no}"))
