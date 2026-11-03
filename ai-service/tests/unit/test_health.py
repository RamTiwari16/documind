import logging

import pytest
from fastapi.testclient import TestClient

from app.config import Settings
from app.logging_config import JsonFormatter
from app.main import create_app


def test_health_returns_ok_without_an_api_key(settings: Settings) -> None:
    client = TestClient(create_app(settings))

    response = client.get("/health")

    assert response.status_code == 200
    assert response.json() == {"status": "ok"}


@pytest.mark.usefixtures("restore_logging")
def test_json_logging_is_configured_when_the_app_starts(settings: Settings) -> None:
    with TestClient(create_app(settings)):
        handlers = logging.getLogger().handlers

        assert len(handlers) == 1
        assert isinstance(handlers[0].formatter, JsonFormatter)


def test_interactive_docs_and_openapi_are_not_exposed(settings: Settings) -> None:
    client = TestClient(create_app(settings))

    assert client.get("/docs").status_code == 404
    assert client.get("/redoc").status_code == 404
    assert client.get("/openapi.json").status_code == 404
