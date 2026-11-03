import logging
from collections.abc import Iterator

import pytest

from app.config import Settings

TEST_API_KEY = "test-internal-key-0123456789abcdef"


@pytest.fixture
def settings() -> Settings:
    return Settings(_env_file=None, internal_api_key=TEST_API_KEY)


@pytest.fixture
def restore_logging() -> Iterator[None]:
    """For tests that call `configure_logging`, which replaces the root handlers."""
    root = logging.getLogger()
    handlers, level = root.handlers[:], root.level
    yield
    root.handlers[:], root.level = handlers, level
