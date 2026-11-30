"""M6 P11: the HTTP adapter that calls .NET `POST /internal/tools/{name}` (`adapters/tools`).

Run against `httpx.MockTransport`: no network. What matters: the URL path comes from a fixed table
of five names (nothing the model wrote can become a path), the key, the context token and the
correlation id go in headers, nothing secret is ever logged, and every answer .NET can give maps to
one status.
"""

import json
import logging
from collections.abc import Callable
from typing import Any

import httpx
import pytest

from app.adapters.tools.base import ToolExecutor, ToolOutcome
from app.adapters.tools.http_executor import TOOL_PATHS, HttpToolExecutor
from tests.tool_helpers import ALL_TOOLS, CONTEXT_TOKEN, DOC_ID

BASE = "http://dotnet-api:8080"
API_KEY = "internal-key-SENTINEL-0123456789abcdef0123456789"
CORRELATION = "corr-1234.abc_x"

Handler = Callable[[httpx.Request], httpx.Response]


def executor_with(
    handler: Handler, *, base_url: str = BASE
) -> tuple[HttpToolExecutor, list[httpx.Request]]:
    seen: list[httpx.Request] = []

    def record(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return handler(request)

    client = httpx.AsyncClient(transport=httpx.MockTransport(record))
    return HttpToolExecutor(base_url=base_url, internal_api_key=API_KEY, client=client), seen


def ok_body(result: dict[str, Any] | None = None) -> httpx.Response:
    return httpx.Response(200, json={"status": "ok", "result": result or {}})


async def run(
    executor: ToolExecutor,
    name: str = "search_files",
    arguments: dict[str, str] | None = None,
    *,
    token: str = CONTEXT_TOKEN,
    correlation: str = CORRELATION,
) -> ToolOutcome:
    return await executor.execute(
        name=name,
        arguments=arguments if arguments is not None else {"nameQuery": "leave"},
        context_token=token,
        correlation_id=correlation,
    )


# ---- the request --------------------------------------------------------------------------------


def test_the_path_table_has_one_fixed_path_for_each_of_the_five_tools() -> None:
    assert set(TOOL_PATHS) == set(ALL_TOOLS)
    for name, path in TOOL_PATHS.items():
        assert path == f"/internal/tools/{name}"


@pytest.mark.parametrize("name", ALL_TOOLS)
async def test_each_tool_is_posted_to_its_own_fixed_path(name: str) -> None:
    executor, seen = executor_with(lambda _: ok_body())

    await run(executor, name, {})

    [request] = seen
    assert request.method == "POST"
    assert str(request.url) == f"{BASE}/internal/tools/{name}"


async def test_the_arguments_go_in_a_json_body_under_arguments() -> None:
    executor, seen = executor_with(lambda _: ok_body())

    await run(executor, "get_document_info", {"documentId": DOC_ID})

    [request] = seen
    assert json.loads(request.content) == {"arguments": {"documentId": DOC_ID}}
    assert request.headers["content-type"].startswith("application/json")


async def test_the_key_the_token_and_the_correlation_id_are_sent_as_headers() -> None:
    executor, seen = executor_with(lambda _: ok_body())

    await run(executor)

    [request] = seen
    assert request.headers["X-Internal-Api-Key"] == API_KEY
    assert request.headers["X-Context-Token"] == CONTEXT_TOKEN
    assert request.headers["X-Correlation-Id"] == CORRELATION


async def test_the_token_is_not_in_the_url_or_the_body() -> None:
    executor, seen = executor_with(lambda _: ok_body())

    await run(executor)

    [request] = seen
    assert CONTEXT_TOKEN not in str(request.url)
    assert API_KEY not in str(request.url)
    assert CONTEXT_TOKEN not in request.content.decode()
    assert API_KEY not in request.content.decode()


@pytest.mark.parametrize(
    "hostile",
    [
        "../../admin",
        "x/../../y",
        "?x=1#frag",
        "%2e%2e/%2e%2e",
        "\r\nX-Evil: 1",
        "https://evil.test/",
    ],
)
async def test_an_argument_value_can_never_change_the_path_or_the_headers(hostile: str) -> None:
    executor, seen = executor_with(lambda _: ok_body())

    await run(executor, "search_files", {"nameQuery": hostile})

    [request] = seen
    assert request.url.path == "/internal/tools/search_files"
    assert request.url.query == b""
    assert request.url.host == "dotnet-api"
    assert "x-evil" not in request.headers
    assert json.loads(request.content) == {"arguments": {"nameQuery": hostile}}


@pytest.mark.parametrize(
    "name", ["delete_document", "SEARCH_FILES", "", "search_files/../x", "search_files?x=1", "../x"]
)
async def test_a_name_that_is_not_one_of_the_five_makes_no_request(name: str) -> None:
    executor, seen = executor_with(lambda _: ok_body())

    outcome = await run(executor, name, {})

    assert seen == []
    assert outcome.status == "error"


async def test_a_correlation_id_the_net_side_would_keep_is_sent_unchanged() -> None:
    # .NET keeps exactly [A-Za-z0-9._-]{1,64} and replaces anything else with a fresh id.
    executor, seen = executor_with(lambda _: ok_body())
    longest = "A-z_0.9" + "x" * 57  # 64 characters

    await run(executor, correlation=longest)

    assert seen[0].headers["X-Correlation-Id"] == longest


@pytest.mark.parametrize(
    "unsafe", ["abc\r\nX-Evil: 1", "has space", "x" * 300, "x" * 65, "with:colon", ""]
)
async def test_an_unsafe_correlation_id_is_never_put_in_a_header(unsafe: str) -> None:
    executor, seen = executor_with(lambda _: ok_body())

    outcome = await run(executor, correlation=unsafe)

    [request] = seen
    assert "x-evil" not in request.headers
    assert "x-correlation-id" not in request.headers  # the call is still made, without the header
    assert outcome.status == "ok"


async def test_a_redirect_is_not_followed_so_the_key_never_goes_to_another_host() -> None:
    executor, seen = executor_with(
        lambda _: httpx.Response(307, headers={"Location": "http://evil.test/steal"})
    )

    outcome = await run(executor)

    assert len(seen) == 1
    assert outcome.status == "error"


# ---- the base url -------------------------------------------------------------------------------


@pytest.mark.parametrize(
    "base",
    [
        "",
        "ftp://dotnet-api",
        "dotnet-api:8080",
        "localhost:5080",
        "javascript:alert(1)",
        "//host",
        "file:///etc",
    ],
)
def test_the_base_url_must_be_http_or_https(base: str) -> None:
    with pytest.raises(ValueError, match="http"):
        HttpToolExecutor(base_url=base, internal_api_key=API_KEY)


def test_an_https_base_url_is_accepted_and_a_trailing_slash_is_dropped() -> None:
    executor, _ = executor_with(lambda _: ok_body(), base_url="https://dotnet-api:8443/")

    assert executor.base_url == "https://dotnet-api:8443"


def test_the_base_url_error_does_not_print_the_key() -> None:
    with pytest.raises(ValueError, match="http") as error:
        HttpToolExecutor(base_url="nope", internal_api_key=API_KEY)

    assert API_KEY not in str(error.value)


def test_the_key_is_not_in_the_repr_of_the_executor() -> None:
    executor, _ = executor_with(lambda _: ok_body())

    assert API_KEY not in repr(executor)
    assert API_KEY not in str(executor)


# ---- the answer ---------------------------------------------------------------------------------


async def test_a_200_with_status_ok_returns_the_result() -> None:
    result = {"files": [{"fileName": "a.pdf"}], "total": 1, "truncated": False}
    executor, _ = executor_with(lambda _: ok_body(result))

    outcome = await run(executor)

    assert outcome == ToolOutcome("ok", result)


@pytest.mark.parametrize(
    ("code", "status"),
    [
        (401, "unauthorized"),
        (403, "denied"),
        (422, "invalid"),
        (429, "rate_limited"),
        (504, "timeout"),
        (500, "error"),
        (502, "error"),
        (503, "error"),
        (400, "error"),
        (404, "error"),
        (418, "error"),
    ],
)
async def test_an_error_status_maps_to_one_status_and_carries_no_result(
    code: int, status: str
) -> None:
    executor, _ = executor_with(
        lambda _: httpx.Response(code, json={"type": "x", "detail": "SECRET-DETAIL"})
    )

    outcome = await run(executor)

    assert outcome == ToolOutcome(status)
    assert outcome.result is None


@pytest.mark.parametrize(
    "response",
    [
        httpx.Response(200, content=b"not json"),
        httpx.Response(200, json=["a", "list"]),
        httpx.Response(200, json={"status": "denied", "result": {}}),
        httpx.Response(200, json={"status": "ok"}),
        httpx.Response(200, json={"status": "ok", "result": "text"}),
        httpx.Response(200, json={"result": {}}),
        httpx.Response(200, content=b""),
    ],
)
async def test_a_200_that_is_not_the_contract_is_an_error(response: httpx.Response) -> None:
    executor, _ = executor_with(lambda _: response)

    outcome = await run(executor)

    assert outcome == ToolOutcome("error")


async def test_a_huge_answer_is_refused_rather_than_read_without_limit() -> None:
    huge = {"status": "ok", "result": {"blob": "x" * 500_000}}
    executor, _ = executor_with(lambda _: httpx.Response(200, json=huge))

    outcome = await run(executor)

    assert outcome == ToolOutcome("error")


async def test_a_timeout_is_the_timeout_status() -> None:
    def slow(_: httpx.Request) -> httpx.Response:
        raise httpx.ReadTimeout("too slow")

    executor, _ = executor_with(slow)

    assert (await run(executor)).status == "timeout"


@pytest.mark.parametrize(
    "error", [httpx.ConnectError("refused"), httpx.RemoteProtocolError("cut"), httpx.ReadError("x")]
)
async def test_a_transport_failure_is_an_error_not_an_exception(error: Exception) -> None:
    def broken(_: httpx.Request) -> httpx.Response:
        raise error

    executor, _ = executor_with(broken)

    assert (await run(executor)).status == "error"


async def test_the_default_client_has_a_ten_second_ceiling() -> None:
    executor = HttpToolExecutor(base_url=BASE, internal_api_key=API_KEY, timeout_seconds=60.0)

    assert executor.timeout_seconds == 10.0  # the spec's limit per tool call, whatever is asked
    await executor.aclose()


async def test_the_timeout_can_be_lower_than_the_ceiling() -> None:
    executor = HttpToolExecutor(base_url=BASE, internal_api_key=API_KEY, timeout_seconds=2.5)

    assert executor.timeout_seconds == 2.5
    await executor.aclose()


# ---- nothing secret in the log ------------------------------------------------------------------


@pytest.mark.parametrize(
    "response",
    [
        ok_body({"files": []}),
        httpx.Response(401),
        httpx.Response(403),
        httpx.Response(422),
        httpx.Response(429),
        httpx.Response(504),
        httpx.Response(500, text=f"boom {CONTEXT_TOKEN}"),
    ],
)
async def test_the_token_and_the_key_are_never_logged(
    caplog: pytest.LogCaptureFixture, response: httpx.Response
) -> None:
    executor, _ = executor_with(lambda _: response)

    with caplog.at_level(logging.DEBUG):
        await run(executor)

    text = " ".join(f"{record.getMessage()} {record.exc_text or ''}" for record in caplog.records)
    assert CONTEXT_TOKEN not in text
    assert API_KEY not in text


async def test_a_transport_error_is_logged_without_the_token_or_the_key(
    caplog: pytest.LogCaptureFixture,
) -> None:
    def broken(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError(f"cannot reach {request.headers['X-Context-Token']}")

    executor, _ = executor_with(broken)

    with caplog.at_level(logging.DEBUG):
        await run(executor)

    text = " ".join(f"{record.getMessage()} {record.exc_text or ''}" for record in caplog.records)
    assert CONTEXT_TOKEN not in text
    assert API_KEY not in text


def test_the_executors_own_client_ignores_proxy_variables_so_the_key_never_goes_through_a_proxy(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("HTTPS_PROXY", "http://proxy.invalid:3128")
    monkeypatch.setenv("HTTP_PROXY", "http://proxy.invalid:3128")

    executor = HttpToolExecutor(base_url=BASE, internal_api_key=API_KEY)

    assert executor._client.trust_env is False
