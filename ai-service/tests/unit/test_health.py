import logging

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from app.api.security import INTERNAL_API_KEY_HEADER
from app.config import Settings
from app.logging_config import JsonFormatter
from app.main import create_app, create_app_from_env
from tests.conftest import TEST_API_KEY


def test_health_returns_ok_without_an_api_key(settings: Settings) -> None:
    client = TestClient(create_app(settings))

    response = client.get("/health")

    assert response.status_code == 200
    assert response.json() == {"status": "ok"}


def test_interactive_docs_and_openapi_are_not_exposed(settings: Settings) -> None:
    client = TestClient(create_app(settings))
    headers = {INTERNAL_API_KEY_HEADER: TEST_API_KEY}

    assert client.get("/docs", headers=headers).status_code == 404
    assert client.get("/redoc", headers=headers).status_code == 404
    assert client.get("/openapi.json", headers=headers).status_code == 404


@pytest.mark.usefixtures("restore_logging")
def test_uvicorn_entry_point_reads_the_environment_and_configures_json_logging(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("LOG_LEVEL", "WARNING")

    app = create_app_from_env()

    assert isinstance(app, FastAPI)
    handlers = logging.getLogger().handlers
    assert len(handlers) == 1
    assert isinstance(handlers[0].formatter, JsonFormatter)
    assert logging.getLogger().level == logging.WARNING
