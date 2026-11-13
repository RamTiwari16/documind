from collections.abc import Sequence
from typing import Protocol


class EmbeddingModel(Protocol):
    """Embeddings for both sides of a search. The adapter adds the model's own prefix
    (e5: `passage: ` for documents, `query: ` for questions)."""

    @property
    def model_name(self) -> str: ...

    @property
    def dimension(self) -> int: ...

    async def embed_passages(self, texts: Sequence[str]) -> list[list[float]]: ...

    async def embed_queries(self, texts: Sequence[str]) -> list[list[float]]: ...
