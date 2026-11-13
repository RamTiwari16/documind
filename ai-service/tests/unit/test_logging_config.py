import json
import logging
import sys

import pytest

from app.correlation import correlation_id_var
from app.logging_config import UVICORN_LOGGERS, JsonFormatter, configure_logging


def _record(message: str, level: int = logging.INFO, exc_info: bool = False) -> logging.LogRecord:
    return logging.LogRecord(
        "documind.test",
        level,
        __file__,
        1,
        message,
        None,
        sys.exc_info() if exc_info else None,
    )


def test_log_line_is_valid_json_with_level_logger_and_message() -> None:
    line = JsonFormatter().format(_record("hello"))

    payload = json.loads(line)
    assert payload["level"] == "INFO"
    assert payload["logger"] == "documind.test"
    assert payload["message"] == "hello"
    assert "timestamp" in payload


def test_the_correlation_id_of_the_message_being_handled_is_in_the_log_line() -> None:
    token = correlation_id_var.set("corr-42")
    try:
        line = JsonFormatter().format(_record("working"))
    finally:
        correlation_id_var.reset(token)

    assert json.loads(line)["correlationId"] == "corr-42"


def test_a_log_line_outside_any_message_has_no_correlation_id() -> None:
    assert "correlationId" not in json.loads(JsonFormatter().format(_record("idle")))


def test_log_line_is_a_single_line() -> None:
    line = JsonFormatter().format(_record("first\nsecond"))

    assert "\n" not in line
    assert json.loads(line)["message"] == "first\nsecond"


def test_exception_details_are_included() -> None:
    try:
        raise ValueError("boom")
    except ValueError:
        line = JsonFormatter().format(_record("failed", logging.ERROR, exc_info=True))

    assert "ValueError: boom" in json.loads(line)["exception"]


@pytest.mark.usefixtures("restore_logging")
def test_configure_logging_installs_a_single_json_handler() -> None:
    configure_logging("WARNING")
    configure_logging("WARNING")

    root = logging.getLogger()
    assert len(root.handlers) == 1
    assert isinstance(root.handlers[0].formatter, JsonFormatter)
    assert root.level == logging.WARNING


@pytest.mark.usefixtures("restore_logging")
def test_uvicorn_logs_are_routed_through_the_json_handler() -> None:
    logging.getLogger("uvicorn.access").addHandler(logging.NullHandler())

    configure_logging("INFO")

    for name in UVICORN_LOGGERS:
        logger = logging.getLogger(name)
        assert logger.handlers == []
        assert logger.propagate is True
