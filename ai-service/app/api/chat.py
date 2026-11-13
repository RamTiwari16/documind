"""`POST /v1/chat`: one chat turn as a Server-Sent Events stream (spec 4.5, docs/plan/M3.md).

The route sits behind the default-deny internal-key middleware (it needs no check of its own: an
unauthenticated caller never reaches the body parser). Each event is written as

    event: <name>
    data: <one line of JSON>
    <blank line>

A body that does not validate is answered `422` with field names and error codes only (see
`main.py`): the question is never echoed. Nothing here logs the question, the answer, chunk text
or keys; the correlation id from the `X-Correlation-Id` header (or the body) goes into every log
line of the turn through `correlation_id_var`.

If the client goes away, the response closes the event generator, which closes the model stream:
the upstream call is cancelled instead of running on for nobody.
"""

import logging
import re
import uuid
from collections.abc import AsyncGenerator
from contextlib import aclosing
from typing import Protocol

import anyio
from fastapi import APIRouter, Request
from starlette.responses import JSONResponse, Response, StreamingResponse
from starlette.types import Send

from app.core.chat_models import ChatEvent, ChatRequest, ErrorEvent, format_sse
from app.core.fallback import error_message
from app.correlation import correlation_id_var

logger = logging.getLogger(__name__)

router = APIRouter()

CORRELATION_HEADER = "X-Correlation-Id"
_SAFE_CORRELATION_ID = re.compile(r"[A-Za-z0-9._:-]{1,128}")


class ChatService(Protocol):
    def run(self, request: ChatRequest) -> AsyncGenerator[ChatEvent, None]: ...


class EventStreamResponse(StreamingResponse):
    """A streaming response that closes its generator when the client disconnects.

    Starlette leaves the body iterator suspended after a disconnect until it is garbage
    collected; closing it here is what cancels the upstream model call right away.
    """

    async def stream_response(self, send: Send) -> None:
        try:
            await super().stream_response(send)
        finally:
            close = getattr(self.body_iterator, "aclose", None)
            if close is not None:
                with anyio.CancelScope(shield=True):
                    await close()


def _correlation_id(request: Request, body: ChatRequest) -> str:
    for candidate in (request.headers.get(CORRELATION_HEADER), body.correlation_id):
        if candidate and _SAFE_CORRELATION_ID.fullmatch(candidate):
            return candidate
    return uuid.uuid4().hex


async def _events(
    service: ChatService, body: ChatRequest, correlation_id: str
) -> AsyncGenerator[str, None]:
    correlation_id_var.set(correlation_id)
    try:
        async with aclosing(service.run(body)) as events:
            async for event in events:
                yield format_sse(event)
    except Exception as exc:
        # The service reports its own failures as events; this is the last net. Only the type of
        # the exception is logged, never its text (it can quote the question or a chunk).
        logger.error("chat stream failed: %s", type(exc).__name__)
        yield format_sse(
            ErrorEvent("internal_error", error_message("internal_error", body.user.language))
        )


@router.post("/v1/chat")
async def chat(request: Request, body: ChatRequest) -> Response:
    service: ChatService | None = getattr(request.app.state, "chat_service", None)
    if service is None:
        return JSONResponse({"detail": "The chat service is not ready."}, status_code=503)
    correlation_id = _correlation_id(request, body)
    return EventStreamResponse(
        _events(service, body, correlation_id),
        media_type="text/event-stream",
        headers={
            "Cache-Control": "no-store",
            "X-Accel-Buffering": "no",  # nginx: do not buffer the stream
            CORRELATION_HEADER: correlation_id,
        },
    )
