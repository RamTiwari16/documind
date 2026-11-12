"""Integration tests need a real RabbitMQ and a real Qdrant (ADR-007). Skipped unless the
environment names them.

Set RABBITMQ_HOST, RABBITMQ_PORT, RABBITMQ_USER, RABBITMQ_PASSWORD, QDRANT_URL (and
QDRANT_API_KEY if the server has one), then run `uv run pytest -m integration`. CI sets
INTEGRATION_REQUIRED=1 so that a missing service FAILS the run.
"""

import os
from dataclasses import dataclass

import pytest

REQUIRED = ("RABBITMQ_HOST", "RABBITMQ_USER", "RABBITMQ_PASSWORD", "QDRANT_URL")


@dataclass(frozen=True)
class Services:
    rabbitmq_host: str
    rabbitmq_port: int
    rabbitmq_user: str
    rabbitmq_password: str
    qdrant_url: str
    qdrant_api_key: str | None


@pytest.fixture(scope="session")
def services() -> Services:
    missing = [name for name in REQUIRED if not os.environ.get(name)]
    if missing:
        message = f"integration services not configured (missing {', '.join(missing)})"
        if os.environ.get("INTEGRATION_REQUIRED") == "1":
            pytest.fail(message)
        pytest.skip(message)
    return Services(
        rabbitmq_host=os.environ["RABBITMQ_HOST"],
        rabbitmq_port=int(os.environ.get("RABBITMQ_PORT", "5672")),
        rabbitmq_user=os.environ["RABBITMQ_USER"],
        rabbitmq_password=os.environ["RABBITMQ_PASSWORD"],
        qdrant_url=os.environ["QDRANT_URL"],
        qdrant_api_key=os.environ.get("QDRANT_API_KEY") or None,
    )
