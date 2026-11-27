"""The retrieval score threshold sweep (M3 left `RETRIEVAL_SCORE_THRESHOLD` a starting value).

For each threshold, using retrieval alone (the embedder and the vector store: no model is called, no
quota is spent):

* **hit rate**: of the cases that name an `expectedDocument`, how many have a chunk of it at or
  above the threshold in the top-k;
* **would try to answer**: of the cases that must be refused, how many still have at least one chunk
  above the threshold. Those are the questions where the assistant would put unrelated text in front
  of the model instead of saying "not found" at once.

A higher threshold refuses more (fewer unrelated chunks) and also misses more real answers: the
table shows where the two curves cross. Follow-up cases are skipped (their question needs the
model's rewrite to stand alone).
"""

from collections.abc import Sequence
from dataclasses import dataclass
from uuid import UUID

from app.adapters.embeddings.base import EmbeddingModel
from app.adapters.vectorstore.base import SearchHit, VectorStore
from eval import corpus
from eval.dataset import EvalCase


@dataclass(frozen=True, slots=True)
class SweepRow:
    threshold: float
    hit_rate: float | None
    would_try_to_answer_rate: float | None
    hit_cases: int
    refuse_cases: int


def default_thresholds() -> list[float]:
    return [round(0.70 + 0.02 * step, 2) for step in range(0, 11)]  # 0.70 .. 0.90


async def sweep(
    cases: Sequence[EvalCase],
    *,
    embedder: EmbeddingModel,
    store: VectorStore,
    top_k: int,
    thresholds: Sequence[float],
) -> list[SweepRow]:
    eligible = [case for case in cases if not case.history]
    hits_by_case: dict[str, list[SearchHit]] = {}
    for case in eligible:
        [vector] = await embedder.embed_queries([case.question])
        folder_ids = [corpus.folder(key).id for key in case.allowed_folders]
        hits_by_case[case.id] = await store.search(vector, folder_ids, top_k, None)

    expecting = [case for case in eligible if case.expected_document is not None]
    refusing = [case for case in eligible if case.must_refuse]
    rows: list[SweepRow] = []
    for threshold in thresholds:
        found = sum(
            1
            for case in expecting
            if any(
                hit.score >= threshold and hit.payload.get("documentId") == str(_expected_id(case))
                for hit in hits_by_case[case.id]
            )
        )
        tried = sum(
            1 for case in refusing if any(hit.score >= threshold for hit in hits_by_case[case.id])
        )
        rows.append(
            SweepRow(
                threshold=threshold,
                hit_rate=found / len(expecting) if expecting else None,
                would_try_to_answer_rate=tried / len(refusing) if refusing else None,
                hit_cases=len(expecting),
                refuse_cases=len(refusing),
            )
        )
    return rows


def _expected_id(case: EvalCase) -> UUID:
    if case.expected_document is None:
        raise ValueError("the case names no expected document")
    return corpus.document(case.expected_document).id
