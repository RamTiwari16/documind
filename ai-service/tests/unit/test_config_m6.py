"""M6 P12 (config): the new settings, their limits, `.env.example`, the worst-case silence and the
wiring in the composition root (no network: nothing is called)."""

from pathlib import Path

import pytest
from pydantic import ValidationError

from app.adapters.tools.http_executor import HttpToolExecutor
from app.chat_composition import build_chat_config, build_tool_executor
from app.config import Settings
from tests.conftest import TEST_API_KEY

AI_SERVICE_ROOT = Path(__file__).resolve().parents[2]
M6_SETTINGS = (
    "TOOLS_BASE_URL",
    "TOOL_TIMEOUT_SECONDS",
    "TOOL_MAX_ITERATIONS",
    "LLM_ROUTES",
    "LLM_BREAKER_FAILURES",
    "LLM_BREAKER_COOLDOWN_SECONDS",
)


def settings_with(**changes: object) -> Settings:
    return Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


def env_example() -> dict[str, str]:
    lines = (AI_SERVICE_ROOT / ".env.example").read_text(encoding="utf-8").splitlines()
    return {
        line.split("=", 1)[0].strip(): line.split("=", 1)[1].strip()
        for line in lines
        if line.strip() and not line.lstrip().startswith("#") and "=" in line
    }


def test_every_m6_setting_is_a_field_and_is_in_the_env_example() -> None:
    fields = {name.upper() for name in Settings.model_fields}

    assert set(M6_SETTINGS) <= fields
    assert set(M6_SETTINGS) <= set(env_example())


def test_the_env_example_holds_no_secret_for_the_new_settings() -> None:
    values = env_example()

    assert values["LLM_ROUTES"] == ""
    assert "key" not in values["TOOLS_BASE_URL"].lower()
    assert values["INTERNAL_API_KEY"] == ""  # the one secret the tool calls use stays empty


def test_the_m6_defaults_follow_the_plan() -> None:
    settings = settings_with()

    assert settings.tools_base_url is None  # no tools until the .NET address is configured
    assert settings.tool_timeout_seconds == 10
    assert settings.tool_max_iterations == 3
    assert settings.llm_routes == {}
    assert settings.llm_breaker_failures == 5
    assert settings.llm_breaker_cooldown_seconds == 60


def test_the_m6_settings_come_from_their_environment_variables(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("TOOLS_BASE_URL", "http://api:8080/")
    monkeypatch.setenv("TOOL_TIMEOUT_SECONDS", "4.5")
    monkeypatch.setenv("TOOL_MAX_ITERATIONS", "2")
    monkeypatch.setenv("LLM_BREAKER_FAILURES", "7")
    monkeypatch.setenv("LLM_BREAKER_COOLDOWN_SECONDS", "15")

    settings = Settings(_env_file=None)

    assert settings.tools_base_url == "http://api:8080"
    assert settings.tool_timeout_seconds == 4.5
    assert settings.tool_max_iterations == 2
    assert settings.llm_breaker_failures == 7
    assert settings.llm_breaker_cooldown_seconds == 15


@pytest.mark.parametrize(
    "changes",
    [
        {"tool_timeout_seconds": 10.5},  # the spec's limit is 10 seconds per call
        {"tool_timeout_seconds": 0},
        {"tool_timeout_seconds": -1},
        {"tool_max_iterations": 4},  # the spec's limit is three iterations
        {"tool_max_iterations": 0},
        {"llm_breaker_failures": 0},
        {"llm_breaker_cooldown_seconds": 0},
        {"llm_breaker_cooldown_seconds": -5},
        {"tools_base_url": "api:8080"},
        {"tools_base_url": "ftp://api"},
        {"tools_base_url": "javascript:alert(1)"},
    ],
)
def test_nonsense_m6_settings_are_rejected(changes: dict[str, object]) -> None:
    with pytest.raises(ValidationError):
        settings_with(**changes)


def test_the_maximum_allowed_values_are_accepted() -> None:
    settings = settings_with(
        tool_timeout_seconds=10, tool_max_iterations=3, tools_base_url="https://api"
    )

    assert (settings.tool_timeout_seconds, settings.tool_max_iterations) == (10, 3)


# ---- the longest silence ------------------------------------------------------------------------


def test_without_tools_the_worst_case_silence_is_the_m5_number() -> None:
    settings = settings_with(
        gemini_api_key="g" * 20, llm_model_main="m", llm_model_small="s", ollama_model="llama"
    )

    assert settings.worst_case_first_token_seconds == 10 + 10 + 5 + 3 * 30 + (1 + 2) + 120


def test_with_tools_a_first_choice_that_ends_in_no_tool_adds_one_silent_small_model_call() -> None:
    # classifier, tool choice (no event yet), rewrite, search, then the answer: no `tool` event has
    # been sent when the loop gives up on its first iteration, so nothing resets the relay's timer.
    settings = settings_with(
        gemini_api_key="g" * 20,
        llm_model_main="m",
        llm_model_small="s",
        ollama_model="llama",
        tools_base_url="http://api:8080",
    )

    assert settings.worst_case_first_token_seconds == 10 + 10 + 10 + 5 + 3 * 30 + (1 + 2) + 120


def test_the_worst_case_with_tools_follows_the_small_model_limit() -> None:
    quick = settings_with(llm_rewrite_timeout_seconds=1, tools_base_url="http://api")
    slow = settings_with(llm_rewrite_timeout_seconds=60, tools_base_url="http://api")

    assert slow.worst_case_first_token_seconds - quick.worst_case_first_token_seconds == 3 * 59


# ---- the composition root -----------------------------------------------------------------------


def test_the_chat_config_carries_the_tool_limits() -> None:
    config = build_chat_config(settings_with(tool_timeout_seconds=6, tool_max_iterations=2))

    assert config.tool_timeout_seconds == 6
    assert config.tool_max_iterations == 2


def test_no_tools_base_url_means_no_tool_executor() -> None:
    closers: list = []  # type: ignore[type-arg]

    assert build_tool_executor(settings_with(), closers) is None
    assert closers == []


async def test_a_tools_base_url_builds_the_http_executor_and_registers_its_closer() -> None:
    closers: list = []  # type: ignore[type-arg]

    executor = build_tool_executor(
        settings_with(tools_base_url="http://api:8080", tool_timeout_seconds=7), closers
    )

    assert isinstance(executor, HttpToolExecutor)
    assert executor.base_url == "http://api:8080"
    assert executor.timeout_seconds == 7
    assert len(closers) == 1
    await closers[0]()


def test_the_executor_does_not_expose_the_internal_key_in_its_repr() -> None:
    executor = build_tool_executor(settings_with(tools_base_url="http://api:8080"), [])

    assert TEST_API_KEY not in repr(executor)


def test_the_breaker_settings_reach_the_resilient_client() -> None:
    from app.chat_composition import build_llm

    llm = build_llm(
        settings_with(ollama_model="local", llm_breaker_failures=2, llm_breaker_cooldown_seconds=9),
        [],
    )

    assert llm.breaker_settings == (2, 9.0)  # type: ignore[attr-defined]


# ---- the relay's idle limit (review round 1) ----------------------------------------------------


def test_the_relay_idle_limit_is_the_five_minutes_the_net_side_defaults_to() -> None:
    from app.config import STREAM_IDLE_LIMIT_SECONDS

    assert STREAM_IDLE_LIMIT_SECONDS == 300


def test_the_default_settings_with_tools_on_stay_under_the_relay_limit_and_start_quietly(
    caplog: pytest.LogCaptureFixture,
) -> None:
    import logging

    from app.chat_composition import warn_if_silence_can_exceed_the_relay_limit
    from app.config import STREAM_IDLE_LIMIT_SECONDS

    settings = settings_with(
        gemini_api_key="g" * 20,
        llm_model_main="main",
        llm_model_small="small",
        ollama_model="llama",
        tools_base_url="http://api:8080",
    )

    with caplog.at_level(logging.WARNING):
        warn_if_silence_can_exceed_the_relay_limit(settings)

    assert settings.worst_case_first_token_seconds <= STREAM_IDLE_LIMIT_SECONDS
    assert [r for r in caplog.records if "longest silence" in r.getMessage()] == []
