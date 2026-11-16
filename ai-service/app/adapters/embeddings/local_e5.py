"""Local multilingual e5 embeddings through sentence-transformers (Apache-2.0), as spec 3 fixes.

e5 models are trained with a prefix on every text: `passage: ` for documents, `query: ` for
questions. Vectors are normalised, so cosine distance is a dot
product. The library pulls in torch, so it is an optional extra (`uv sync --extra embeddings`,
which the Docker image does) and is imported only when the first text arrives. Encoding is CPU
bound, so it runs in a thread and the event loop stays free for the broker heartbeat.
"""

import asyncio
import importlib
import threading
from collections.abc import Sequence
from typing import Any

PASSAGE_PREFIX = "passage: "
QUERY_PREFIX = "query: "


class LocalE5Embedder:
    def __init__(self, model_name: str, *, batch_size: int = 32, device: str = "cpu") -> None:
        self._model_name = model_name
        self._batch_size = batch_size
        self._device = device
        self._model: Any = None
        self._lock = threading.Lock()

    @property
    def model_name(self) -> str:
        return self._model_name

    @property
    def dimension(self) -> int:
        return int(self._loaded().get_sentence_embedding_dimension())

    async def embed_passages(self, texts: Sequence[str]) -> list[list[float]]:
        if not texts:
            return []
        return await asyncio.to_thread(self._encode, [PASSAGE_PREFIX + text for text in texts])

    async def embed_queries(self, texts: Sequence[str]) -> list[list[float]]:
        if not texts:
            return []
        return await asyncio.to_thread(self._encode, [QUERY_PREFIX + text for text in texts])

    def _encode(self, prefixed: list[str]) -> list[list[float]]:
        vectors = self._loaded().encode(
            prefixed,
            batch_size=self._batch_size,
            normalize_embeddings=True,
            show_progress_bar=False,
        )
        return [list(map(float, vector.tolist())) for vector in vectors]

    def _loaded(self) -> Any:
        with self._lock:
            if self._model is None:
                try:
                    library = importlib.import_module("sentence_transformers")
                except ImportError as exc:
                    raise RuntimeError(
                        "sentence-transformers is not installed: install the `embeddings` extra "
                        "(uv sync --extra embeddings)."
                    ) from exc
                self._model = library.SentenceTransformer(self._model_name, device=self._device)
            return self._model
