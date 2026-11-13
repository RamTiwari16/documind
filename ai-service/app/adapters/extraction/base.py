from typing import Protocol

from app.core.chunking import PageText


class TextExtractor(Protocol):
    """Turns the bytes of a document into text per page.

    Raises PermanentIngestionError when it cannot.
    """

    def extract(self, data: bytes) -> list[PageText]: ...
