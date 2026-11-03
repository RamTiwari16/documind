from fastapi import FastAPI

from app.api import health
from app.api.security import InternalApiKeyMiddleware
from app.config import Settings
from app.logging_config import configure_logging

PUBLIC_PATHS = frozenset({"/health"})


def create_app(settings: Settings | None = None) -> FastAPI:
    """Build the app. Every route except PUBLIC_PATHS requires the internal API key."""
    settings = settings or Settings()
    app = FastAPI(
        title="DocuMind AI Service",
        docs_url=None,
        redoc_url=None,
        openapi_url=None,
    )
    app.add_middleware(
        InternalApiKeyMiddleware,
        api_key=settings.internal_api_key.get_secret_value(),
        public_paths=PUBLIC_PATHS,
    )
    app.include_router(health.router)
    return app


def create_app_from_env() -> FastAPI:
    """Entry point for `uvicorn app.main:create_app_from_env --factory`.

    Configures JSON logging first: uvicorn calls the factory before its own startup log lines.
    """
    settings = Settings()
    configure_logging(settings.log_level)
    return create_app(settings)
