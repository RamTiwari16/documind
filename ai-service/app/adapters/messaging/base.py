from typing import Protocol

from app.core.messages import DocumentFailed, DocumentIngested


class EventPublisher(Protocol):
    async def publish_ingested(
        self, event: DocumentIngested, correlation_id: str | None
    ) -> None: ...

    async def publish_failed(self, event: DocumentFailed, correlation_id: str | None) -> None: ...
