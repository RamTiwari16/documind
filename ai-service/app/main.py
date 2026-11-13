from collections.abc import AsyncIterator
from contextlib import asynccontextmanager

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from starlette.responses import JSONResponse

from app.api import chat, health
from app.api.chat import ChatService
from app.api.security import InternalApiKeyMiddleware
from app.chat_composition import build_chat_runtime
from app.config import Settings
from app.logging_config import configure_logging

PUBLIC_PATHS = frozenset({"/health"})
MAX_REPORTED_ERRORS = 20


async def _invalid_request(_: Request, error: RequestValidationError) -> JSONResponse:
    """422 with field names and error codes only. FastAPI's default body echoes each rejected
    value (`input`) and the validator's message, which would put the user's question, and anything
    else they sent, into a response and into whatever logs it. Here nothing of the request comes
    back."""
    problems = [
        {"field": ".".join(str(part) for part in item["loc"][1:]), "code": item["type"]}
        for item in error.errors()[:MAX_REPORTED_ERRORS]
    ]
    return JSONResponse({"detail": "The request is invalid.", "errors": problems}, status_code=422)


def create_app(
    settings: Settings | None = None, *, chat_service: ChatService | None = None
) -> FastAPI:
    """Build the app. Every route except PUBLIC_PATHS requires the internal API key.

    Without `chat_service` the real chat turn (Gemini, Ollama, Qdrant, the e5 model) is built when
    the app starts; tests pass a service built from fakes instead.
    """
    settings = settings or Settings()

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        runtime = None
        if chat_service is None:
            runtime = await build_chat_runtime(settings)
            app.state.chat_service = runtime.orchestrator
        try:
            yield
        finally:
            if runtime is not None:
                await runtime.aclose()

    app = FastAPI(
        title="DocuMind AI Service",
        docs_url=None,
        redoc_url=None,
        openapi_url=None,
        lifespan=lifespan,
    )
    if chat_service is not None:
        app.state.chat_service = chat_service
    app.add_exception_handler(RequestValidationError, _invalid_request)  # type: ignore[arg-type]
    app.add_middleware(
        InternalApiKeyMiddleware,
        api_key=settings.internal_api_key.get_secret_value(),
        public_paths=PUBLIC_PATHS,
    )
    app.include_router(health.router)
    app.include_router(chat.router)
    return app


def create_app_from_env() -> FastAPI:
    """Entry point for `uvicorn app.main:create_app_from_env --factory`.

    Configures JSON logging first: uvicorn calls the factory before its own startup log lines.
    """
    settings = Settings()
    configure_logging(settings.log_level)
    return create_app(settings)
