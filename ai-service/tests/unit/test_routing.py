"""M6 P9: the routing table (spec component 18): each task uses the model its entry names, the table
comes from configuration, a bad table stops the service at start-up, and the four internal tasks
stay optional work whatever the table says."""

import typing
from collections.abc import Awaitable, Callable

import pytest
from pydantic import ValidationError

from app.adapters.llm.base import (
    OPTIONAL_TASKS,
    LlmMessage,
    LlmRequest,
    LlmTask,
    LlmUnavailableError,
)
from app.adapters.llm.fake import FakeLlmClient, fail, reply
from app.adapters.llm.resilient import ResilientLlmClient
from app.chat_composition import build_llm
from app.config import Settings
from app.core.routing import DEFAULT_TIERS, RoutingError, RoutingTable
from tests.conftest import TEST_API_KEY
from tests.unit.test_gemini_client import StubModels, client_with, events_of, piece, request

ALL_TASKS: tuple[LlmTask, ...] = typing.get_args(LlmTask)
INTERNAL_TASKS = ("rewrite", "intent", "history_summary", "tool_choice")


def settings_with(**changes: object) -> Settings:
    return Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


# ---- the table ----------------------------------------------------------------------------------


def test_there_are_six_tasks_and_tool_choice_is_one_of_them() -> None:
    assert set(ALL_TASKS) == {
        "answer",
        "summarize",
        "rewrite",
        "intent",
        "history_summary",
        "tool_choice",
    }


def test_the_default_table_is_the_one_of_the_spec() -> None:
    table = RoutingTable.default()

    assert {task: table.tier_for(task) for task in ALL_TASKS} == {
        "intent": "small",
        "rewrite": "small",
        "history_summary": "small",
        "tool_choice": "small",
        "answer": "main",
        "summarize": "main",
    }
    assert dict(DEFAULT_TIERS) == {task: table.tier_for(task) for task in ALL_TASKS}


def test_an_override_changes_one_entry_and_leaves_the_others() -> None:
    table = RoutingTable.from_overrides({"summarize": "small", "intent": "main"})

    assert table.tier_for("summarize") == "small"
    assert table.tier_for("intent") == "main"
    assert table.tier_for("answer") == "main"
    assert table.tier_for("tool_choice") == "small"


def test_no_override_is_the_default_table() -> None:
    assert RoutingTable.from_overrides({}) == RoutingTable.default()


@pytest.mark.parametrize(
    "overrides",
    [
        {"qa": "main"},  # not a task
        {"answer": "huge"},  # not a tier
        {"answer": ""},
        {"Answer": "main"},  # names are exact
        {"tool_choice": "medium"},
    ],
)
def test_an_unknown_task_or_tier_is_refused(overrides: dict[str, str]) -> None:
    with pytest.raises(RoutingError):
        RoutingTable.from_overrides(overrides)


def test_a_routing_error_never_repeats_the_offending_value_back_as_markup() -> None:
    with pytest.raises(RoutingError) as error:
        RoutingTable.from_overrides({"answer": "huge"})

    assert isinstance(error.value, ValueError)  # so settings validation turns it into a refusal


def test_the_four_internal_tasks_are_the_optional_ones() -> None:
    assert frozenset(INTERNAL_TASKS) == OPTIONAL_TASKS


# ---- the settings -------------------------------------------------------------------------------


def test_the_routes_setting_is_empty_by_default_and_gives_the_default_table() -> None:
    settings = settings_with()

    assert settings.llm_routes == {}
    assert settings.routing == RoutingTable.default()


def test_the_routes_come_from_one_json_environment_variable(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("LLM_ROUTES", '{"summarize": "small", "tool_choice": "main"}')

    settings = Settings(_env_file=None)

    assert settings.routing.tier_for("summarize") == "small"
    assert settings.routing.tier_for("tool_choice") == "main"
    assert settings.routing.tier_for("answer") == "main"


@pytest.mark.parametrize("raw", ['{"qa": "main"}', '{"answer": "huge"}', "[1, 2]", "not json"])
def test_a_bad_routes_value_stops_the_service_at_start_up(
    monkeypatch: pytest.MonkeyPatch, raw: str
) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("LLM_ROUTES", raw)

    with pytest.raises(ValueError):  # noqa: PT011 (ValidationError and SettingsError are both)
        Settings(_env_file=None)


def test_unknown_routes_given_directly_are_a_validation_error() -> None:
    with pytest.raises(ValidationError):
        settings_with(llm_routes={"answer": "huge"})


# ---- each task uses the model its entry names ---------------------------------------------------


@pytest.mark.parametrize("task", ALL_TASKS)
async def test_gemini_sends_each_task_to_the_model_of_its_tier(task: LlmTask) -> None:
    models = StubModels([piece("ok")])
    expected = "small-model" if DEFAULT_TIERS[task] == "small" else "main-model"

    await events_of(client_with(models), request(task))

    assert [call["model"] for call in models.calls] == [expected]


@pytest.mark.parametrize(
    ("task", "tier", "model"),
    [
        ("answer", "small", "small-model"),
        ("summarize", "small", "small-model"),
        ("intent", "main", "main-model"),
        ("rewrite", "main", "main-model"),
        ("history_summary", "main", "main-model"),
        ("tool_choice", "main", "main-model"),
    ],
)
async def test_changing_the_table_changes_the_model_without_changing_code(
    task: LlmTask, tier: str, model: str
) -> None:
    models = StubModels([piece("ok")])
    table = RoutingTable.from_overrides({task: tier})
    client = client_with(models, routes=table)

    await events_of(client, request(task))

    assert [call["model"] for call in models.calls] == [model]
    assert client.model_for(task) == model


def test_the_fake_llm_follows_the_table_too() -> None:
    fake = FakeLlmClient(routes=RoutingTable.from_overrides({"answer": "small"}))

    assert fake.model_for("answer") == "fake-small"
    assert fake.model_for("tool_choice") == "fake-small"
    assert fake.model_for("summarize") == "fake-main"
    assert FakeLlmClient().model_for("tool_choice") == "fake-small"  # the default table


def test_the_composition_root_builds_the_llm_with_the_configured_table() -> None:
    closers: list[Callable[[], Awaitable[None]]] = []
    llm = build_llm(
        settings_with(
            gemini_api_key="test-key-not-real",
            llm_model_main="main-model",
            llm_model_small="small-model",
            llm_routes={"intent": "main", "summarize": "small"},
        ),
        closers,
    )

    assert llm.model_for("intent") == "main-model"
    assert llm.model_for("summarize") == "small-model"
    assert llm.model_for("answer") == "main-model"
    assert llm.model_for("tool_choice") == "small-model"


# ---- "optional work" is not a routing choice ----------------------------------------------------


@pytest.mark.parametrize("task", INTERNAL_TASKS)
async def test_an_internal_task_routed_to_the_main_model_is_still_one_quick_attempt_on_the_primary(
    task: LlmTask,
) -> None:
    sleeps: list[float] = []

    async def no_sleep(seconds: float) -> None:
        sleeps.append(seconds)

    table = RoutingTable.from_overrides({task: "main"})
    primary = FakeLlmClient(responder=lambda _: fail(LlmUnavailableError()), routes=table)
    fallback = FakeLlmClient([reply("local answer")])
    client = ResilientLlmClient(primary, fallback, sleep=no_sleep)
    internal = LlmRequest(task=task, messages=(LlmMessage("user", "q"),), max_output_tokens=50)

    with pytest.raises(LlmUnavailableError):
        [event async for event in client.stream(internal)]

    assert primary.calls == 1  # no retries
    assert fallback.calls == 0  # no Ollama
    assert sleeps == []


@pytest.mark.parametrize("task", ["answer", "summarize"])
async def test_the_answer_tasks_keep_their_retries_and_the_fallback_even_on_the_small_tier(
    task: LlmTask,
) -> None:
    async def no_sleep(seconds: float) -> None:
        return None

    table = RoutingTable.from_overrides({task: "small"})
    primary = FakeLlmClient(responder=lambda _: fail(LlmUnavailableError()), routes=table)
    fallback = FakeLlmClient([reply("local answer")])
    client = ResilientLlmClient(primary, fallback, sleep=no_sleep)
    answer = LlmRequest(task=task, messages=(LlmMessage("user", "q"),), max_output_tokens=50)

    events = [event async for event in client.stream(answer)]

    assert primary.calls == 3  # the first attempt and two retries
    assert fallback.calls == 1
    assert any(getattr(event, "fallback_used", False) for event in events)
