import secrets

from starlette.datastructures import Headers
from starlette.responses import JSONResponse
from starlette.types import ASGIApp, Receive, Scope, Send
from starlette.websockets import WebSocketClose

INTERNAL_API_KEY_HEADER = "X-Internal-Api-Key"
POLICY_VIOLATION = 1008


class InternalApiKeyMiddleware:
    """Default-deny: every HTTP request and WebSocket handshake needs the internal API key.

    Only the .NET API may call this service. Pure ASGI on purpose: the check runs before any
    request body is read (an unauthenticated caller cannot make us parse a payload) and it never
    buffers streamed responses. The key is compared in constant time and never echoed back.
    """

    def __init__(self, app: ASGIApp, api_key: str, public_paths: frozenset[str]) -> None:
        self._app = app
        self._expected = api_key.encode()
        self._public_paths = public_paths

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        if scope["type"] in ("http", "websocket") and scope["path"] not in self._public_paths:
            provided = Headers(scope=scope).get(INTERNAL_API_KEY_HEADER, "").encode()
            if not provided or not secrets.compare_digest(provided, self._expected):
                refusal: ASGIApp
                if scope["type"] == "http":
                    refusal = JSONResponse(
                        {"detail": "Invalid or missing internal API key."}, status_code=401
                    )
                else:
                    refusal = WebSocketClose(code=POLICY_VIOLATION)
                await refusal(scope, receive, send)
                return
        await self._app(scope, receive, send)
