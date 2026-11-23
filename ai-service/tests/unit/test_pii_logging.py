"""M5 P8: the logging filter. Log lines never carry Aadhaar, PAN, e-mail or phone values.

`PiiLogFilter(detector)` is a `logging.Filter`: it masks the formatted message and the exception
text of every record, never drops or raises, and when the detector itself fails the line is
withheld (the message is replaced by one fixed text: fail closed). `configure_logging(level,
detector)` installs it on the JSON handler. Tests use the real `JsonFormatter`.
"""

import io
import json
import logging
import sys
from typing import Any

import pytest

from app.adapters.pii.base import PiiDetector, PiiSpan
from app.adapters.pii.presidio_detector import PresidioDetector
from app.correlation import correlation_id_var
from app.logging_config import JsonFormatter, PiiLogFilter, configure_logging
from tests.pii_helpers import (
    AADHAAR_VALUE,
    ALL_VALUES,
    EMAIL_VALUE,
    PAN_VALUE,
    PHONE_VALUE,
    BrokenDetector,
    RegexDetector,
    no_network,  # noqa: F401  (autouse: nothing in this module may use the network)
    placeholder,
)


@pytest.fixture(scope="module")
def detector() -> PresidioDetector:
    return PresidioDetector()


def record(
    message: object,
    args: Any = None,
    *,
    level: int = logging.INFO,
    exc_info: Any = None,
    name: str = "documind.test",
) -> logging.LogRecord:
    return logging.LogRecord(name, level, __file__, 1, message, args, exc_info)


def emit(rec: logging.LogRecord, detector: PiiDetector) -> tuple[str, dict[str, Any]]:
    """The JSON line a handler with the filter writes for `rec`, as text and parsed."""
    stream = io.StringIO()
    handler = logging.StreamHandler(stream)
    handler.setFormatter(JsonFormatter())
    handler.addFilter(PiiLogFilter(detector))
    handler.handle(rec)
    line = stream.getvalue()
    assert line.endswith("\n"), line
    assert line.count("\n") == 1, line
    return line, json.loads(line)


def assert_no_value(line: str) -> None:
    for value in ALL_VALUES:
        assert value not in line
    for part in ("98765", "43210", "6789 0124", "ABCPE1234F"):
        assert part not in line


def test_the_filter_is_a_standard_logging_filter(detector: PresidioDetector) -> None:
    assert isinstance(PiiLogFilter(detector), logging.Filter)


@pytest.mark.parametrize(
    ("value", "entity"),
    [
        (EMAIL_VALUE, "EMAIL"),
        (PAN_VALUE, "PAN"),
        (AADHAAR_VALUE, "AADHAAR"),
        (PHONE_VALUE, "PHONE"),
        ("+91 98765 43210", "PHONE"),
    ],
)
def test_a_value_in_the_message_is_masked(
    detector: PresidioDetector, value: str, entity: str
) -> None:
    line, payload = emit(record(f"lookup failed for {value} (retrying)"), detector)

    assert payload["message"] == f"lookup failed for {placeholder(entity)} (retrying)"
    assert value not in line


def test_a_value_in_the_arguments_of_the_message_is_masked(detector: PresidioDetector) -> None:
    rec = record("user %s asked %d times about %s", (EMAIL_VALUE, 3, PAN_VALUE))

    line, payload = emit(rec, detector)

    assert payload["message"] == (
        f"user {placeholder('EMAIL')} asked 3 times about {placeholder('PAN')}"
    )
    assert_no_value(line)


def test_a_message_that_is_not_a_string_is_masked_too(detector: PresidioDetector) -> None:
    line, payload = emit(record({"email": EMAIL_VALUE, "n": 3}), detector)

    assert EMAIL_VALUE not in line
    assert placeholder("EMAIL") in payload["message"]


def test_a_line_without_a_value_keeps_its_message_and_every_field(
    detector: PresidioDetector,
) -> None:
    token = correlation_id_var.set("corr-77")
    try:
        _, payload = emit(
            record("turn done: 12 chunks, 1,234 tokens, page 12 [1]", level=logging.WARNING),
            detector,
        )
    finally:
        correlation_id_var.reset(token)

    assert payload["message"] == "turn done: 12 chunks, 1,234 tokens, page 12 [1]"
    assert payload["level"] == "WARNING"
    assert payload["logger"] == "documind.test"
    assert payload["correlationId"] == "corr-77"
    assert "timestamp" in payload
    assert "exception" not in payload


def test_a_masked_line_is_still_a_single_json_line_with_its_other_fields(
    detector: PresidioDetector,
) -> None:
    token = correlation_id_var.set("corr-78")
    try:
        _, payload = emit(record(f"first\nsecond {PHONE_VALUE}", level=logging.ERROR), detector)
    finally:
        correlation_id_var.reset(token)

    assert payload["message"] == f"first\nsecond {placeholder('PHONE')}"
    assert (payload["level"], payload["correlationId"]) == ("ERROR", "corr-78")


def test_a_value_in_the_exception_text_is_masked_and_the_exception_is_kept(
    detector: PresidioDetector,
) -> None:
    try:
        raise ValueError(f"bad PAN {PAN_VALUE} for {EMAIL_VALUE}")
    except ValueError:
        rec = record("could not verify", level=logging.ERROR, exc_info=sys.exc_info())

    line, payload = emit(rec, detector)

    assert payload["message"] == "could not verify"
    assert "ValueError" in payload["exception"]
    assert "Traceback" in payload["exception"]
    assert placeholder("PAN") in payload["exception"]
    assert placeholder("EMAIL") in payload["exception"]
    assert_no_value(line)


def test_a_value_in_the_cause_of_an_exception_is_masked(detector: PresidioDetector) -> None:
    try:
        try:
            raise ValueError(f"inner {PHONE_VALUE}")
        except ValueError as inner:
            raise RuntimeError("outer") from inner
    except RuntimeError:
        rec = record("chained", level=logging.ERROR, exc_info=sys.exc_info())

    line, payload = emit(rec, detector)

    assert "RuntimeError" in payload["exception"]
    assert "ValueError" in payload["exception"]
    assert_no_value(line)


def test_the_filter_never_drops_a_record(detector: PresidioDetector) -> None:
    filtering = PiiLogFilter(detector)

    assert filtering.filter(record(f"with {EMAIL_VALUE}"))
    assert filtering.filter(record("without"))
    assert PiiLogFilter(BrokenDetector()).filter(record("with a broken detector"))


def test_a_message_that_cannot_be_formatted_does_not_raise_and_leaks_nothing(
    detector: PresidioDetector,
) -> None:
    rec = record("%d items for %s", ("many", EMAIL_VALUE))

    line, payload = emit(rec, detector)

    assert isinstance(payload["message"], str)
    assert_no_value(line)
    assert "many" not in line


def test_a_broken_detector_withholds_the_line_with_one_fixed_text() -> None:
    first_line, first = emit(record(f"call {PHONE_VALUE} now"), BrokenDetector())
    second_line, second = emit(record("a different message entirely"), BrokenDetector())

    assert first["message"] == second["message"]  # one fixed text, whatever was logged
    assert first["message"]
    assert "call" not in first["message"]
    assert "different" not in second["message"]
    assert_no_value(first_line)
    assert "different" not in second_line
    assert (first["level"], first["logger"]) == ("INFO", "documind.test")


def test_a_broken_detector_withholds_the_exception_text_too() -> None:
    try:
        raise ValueError(f"bad PAN {PAN_VALUE} for {EMAIL_VALUE}")
    except ValueError:
        rec = record("could not verify", level=logging.ERROR, exc_info=sys.exc_info())

    line, payload = emit(rec, BrokenDetector())

    assert "could not verify" not in line
    assert_no_value(line)
    assert "bad PAN" not in line
    assert isinstance(payload["message"], str)


@pytest.mark.usefixtures("restore_logging")
def test_configure_logging_with_a_detector_masks_what_every_logger_writes(
    detector: PresidioDetector, capsys: pytest.CaptureFixture[str]
) -> None:
    configure_logging("INFO", detector)

    logging.getLogger("documind.chat").warning("lookup for %s failed", PAN_VALUE)
    logging.getLogger("uvicorn.access").info("GET /search by %s", EMAIL_VALUE)
    try:
        raise ValueError(f"bad number {PHONE_VALUE}")
    except ValueError:
        logging.getLogger("documind.chat").exception("failed")
    out = capsys.readouterr().out
    # (Presidio itself logs while it analyses: only the lines of the loggers above are compared.)
    lines = [
        payload
        for payload in map(json.loads, out.splitlines())
        if payload["logger"] in ("documind.chat", "uvicorn.access")
    ]

    assert [line["message"] for line in lines] == [
        f"lookup for {placeholder('PAN')} failed",
        f"GET /search by {placeholder('EMAIL')}",
        "failed",
    ]
    assert "ValueError" in lines[2]["exception"]
    assert_no_value(out)


class ChattyDetector:
    """Logs from inside `find`, as Presidio does ("Fetching all recognizers ..."): the log line
    the filter is checking makes the detector log another line, which reaches the filter again."""

    def __init__(self) -> None:
        self.inner = RegexDetector()

    def find(self, text: str) -> list[PiiSpan]:
        logging.getLogger("presidio-analyzer").info("looking at %d characters", len(text))
        return self.inner.find(text)


@pytest.mark.usefixtures("restore_logging")
def test_a_detector_that_logs_while_it_runs_does_not_make_the_filter_recurse(
    capsys: pytest.CaptureFixture[str],
) -> None:
    configure_logging("INFO", ChattyDetector())

    logging.getLogger("documind.chat").warning("call %s now", PHONE_VALUE)
    out = capsys.readouterr().out

    ours = [
        payload
        for payload in map(json.loads, out.splitlines())
        if payload["logger"] == "documind.chat"
    ]
    assert [line["message"] for line in ours] == [f"call {placeholder('PHONE')} now"]
    assert_no_value(out)


@pytest.mark.usefixtures("restore_logging")
def test_configure_logging_installs_one_json_handler_with_one_filter(
    detector: PresidioDetector,
) -> None:
    configure_logging("WARNING", detector)
    configure_logging("WARNING", detector)

    handlers = logging.getLogger().handlers
    assert len(handlers) == 1
    assert isinstance(handlers[0].formatter, JsonFormatter)
    assert sum(isinstance(item, PiiLogFilter) for item in handlers[0].filters) == 1


@pytest.mark.usefixtures("restore_logging")
def test_configure_logging_without_a_detector_still_works() -> None:
    configure_logging("INFO")

    assert len(logging.getLogger().handlers) == 1


@pytest.mark.usefixtures("restore_logging")
def test_a_broken_detector_cannot_make_logging_recurse_or_leak(
    capsys: pytest.CaptureFixture[str],
) -> None:
    configure_logging("INFO", BrokenDetector())

    logging.getLogger("documind.chat").warning("hello %s", EMAIL_VALUE)
    out = capsys.readouterr().out

    lines = out.splitlines()
    assert lines
    assert all(isinstance(json.loads(line)["message"], str) for line in lines)
    assert EMAIL_VALUE not in out
    assert "hello" not in out
