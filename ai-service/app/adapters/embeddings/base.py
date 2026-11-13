from collections.abc import Sequence
from typing import Protocol


class EmbeddingModel(Protocol):
    """Document-side embeddings. The adapter adds the model's own prefix (e5: `passage: `)."""

    @property
    def model_name(self) -> str: ...

    @property
    def dimension(self) -> int: ...

    async def embed_passages(self, texts: Sequence[str]) -> list[list[float]]: ...
