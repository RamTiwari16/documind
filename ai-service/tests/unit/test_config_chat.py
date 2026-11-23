"""M3 settings: models, retrieval, the token budget and Qdrant for the HTTP container."""

import re
from pathlib import Path

import pytest
from pydantic import ValidationError

from app.config import Settings
from tests.conftest import TEST_API_KEY

AI_SERVICE_ROOT = Path(__file__).resolve().parents[2]
SECRET_GEMINI_KEY = "AIza-SECRET-gemini-key-0123456789"


def _env_example_values() -> dict[str, str]:
    lines = (AI_SERVICE_ROOT / ".env.example").read_text(encoding="utf-8").splitlines()
    return {
        line.split("=", 1)[0].strip(): line.split("=", 1)[1].strip()
        for line in lines
        if line.strip() and not line.lstrip().startswith("#") and "=" in line
    }


def test_there_is_no_default_model_name_anywhere() -> None:
    settings = Settings(_env_file=None, internal_api_key=TEST_API_KEY)

    assert settings.llm_model_main is None
    assert settings.llm_model_small is None
    assert settings.ollama_model is None


@pytest.mark.parametrize(
    "names",
    [{}, {"llm_model_main": "some-main-model"}, {"llm_model_small": "some-small-model"}],
)
def test_with_a_gemini_key_both_model_names_are_required(names: dict[str, str]) -> None:
    with pytest.raises(ValidationError) as error:
        Settings(
            _env_file=None,
            internal_api_key=TEST_API_KEY,
            gemini_api_key=SECRET_GEMINI_KEY,  # type: ignore[arg-type]
            **names,  # type: ignore[arg-type]
        )

    message = str(error.value)
    assert "LLM_MODEL_MAIN" in message
    assert "LLM_MODEL_SMALL" in message
    assert SECRET_GEMINI_KEY not in message  # the refusal to start never prints the key


def test_a_gemini_key_with_both_model_names_is_accepted() -> None:
    settings = Settings(
        _env_file=None,
        internal_api_key=TEST_API_KEY,
        gemini_api_key=SECRET_GEMINI_KEY,  # type: ignore[arg-type]
        llm_model_main="some-main-model",
        llm_model_small="some-small-model",
    )

    assert settings.llm_model_main == "some-main-model"
    assert SECRET_GEMINI_KEY not in repr(settings)


def test_without_a_gemini_key_the_service_starts_with_or_without_model_names() -> None:
    Settings(_env_file=None, internal_api_key=TEST_API_KEY)
    Settings(_env_file=None, internal_api_key=TEST_API_KEY, ollama_model="local-model")


def test_model_names_come_from_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("GEMINI_API_KEY", SECRET_GEMINI_KEY)
    monkeypatch.setenv("LLM_MODEL_MAIN", "env-main")
    monkeypatch.setenv("LLM_MODEL_SMALL", "env-small")
    monkeypatch.setenv("OLLAMA_MODEL", "env-local")
    monkeypatch.setenv("RETRIEVAL_TOP_K", "9")

    settings = Settings(_env_file=None)

    assert (settings.llm_model_main, settings.llm_model_small) == ("env-main", "env-small")
    assert settings.ollama_model == "env-local"
    assert settings.retrieval_top_k == 9


def test_the_chat_defaults_follow_the_spec_and_the_plan() -> None:
    settings = Settings(_env_file=None, internal_api_key=TEST_API_KEY)

    assert settings.retrieval_top_k == 6
    assert settings.retrieval_score_threshold == 0.78
    assert (settings.budget_system_tokens, settings.budget_user_context_tokens) == (800, 200)
    assert (settings.budget_memories_tokens, settings.budget_history_tokens) == (200, 1500)
    assert (settings.budget_documents_tokens, settings.budget_answer_tokens) == (4000, 1000)
    assert settings.llm_max_retries == 2
    assert settings.qdrant_collection == "documind_chunks"
    assert settings.embedding_backend == "e5"
    assert settings.embedding_model == "intfloat/multilingual-e5-small"


def test_the_ollama_and_qdrant_urls_lose_a_trailing_slash() -> None:
    settings = Settings(
        _env_file=None,
        internal_api_key=TEST_API_KEY,
        ollama_url="http://ollama:11434/",
        qdrant_url="http://qdrant:6333/",
    )

    assert settings.ollama_url == "http://ollama:11434"
    assert settings.qdrant_url == "http://qdrant:6333"


@pytest.mark.parametrize(
    "changes",
    [
        {"retrieval_top_k": 0},
        {"retrieval_top_k": 21},
        {"retrieval_score_threshold": 1.5},
        {"retrieval_score_threshold": -0.1},
        {"llm_max_retries": 3},
        {"llm_max_retries": -1},
        {"llm_timeout_seconds": 0},
        {"llm_temperature": 2.5},
        {"llm_backoff_base_seconds": 10, "llm_backoff_cap_seconds": 1},
        {"ollama_url": "ollama:11434"},
        {"qdrant_url": "ftp://qdrant"},
        {"ollama_num_ctx": 100},
        {"budget_answer_tokens": 10},
        {"budget_history_tokens": -1},
        {"embedding_backend": "openai"},
        {"llm_model_main": ""},
    ],
)
def test_nonsense_chat_settings_are_rejected(changes: dict[str, object]) -> None:
    with pytest.raises(ValidationError):
        Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


def test_the_qdrant_key_is_masked_in_repr() -> None:
    settings = Settings(
        _env_file=None,
        internal_api_key=TEST_API_KEY,
        qdrant_api_key="qdrant-secret-789",  # type: ignore[arg-type]
    )

    assert "qdrant-secret-789" not in repr(settings)


def test_env_example_ships_every_secret_and_model_name_empty() -> None:
    values = _env_example_values()

    for name in (
        "GEMINI_API_KEY",
        "QDRANT_API_KEY",
        "LLM_MODEL_MAIN",
        "LLM_MODEL_SMALL",
        "OLLAMA_MODEL",
    ):
        assert values[name] == "", name


def test_env_example_describes_the_defaults_of_the_code() -> None:
    # An example that drifts from the code misleads whoever copies it.
    from_example = Settings(
        _env_file=AI_SERVICE_ROOT / ".env.example", internal_api_key=TEST_API_KEY
    )
    from_code = Settings(_env_file=None, internal_api_key=TEST_API_KEY)

    assert from_example.model_dump() == from_code.model_dump()


def test_no_model_name_is_written_into_the_code() -> None:
    pattern = re.compile(r"gemini-\d|gemma|llama\s?\d|qwen|mistral|gpt-\d", re.IGNORECASE)
    offenders = [
        path.name
        for path in (AI_SERVICE_ROOT / "app").rglob("*")
        if path.suffix in {".py", ".j2"} and pattern.search(path.read_text(encoding="utf-8"))
    ]

    assert offenders == []


def settings_with(**changes: object) -> Settings:
    return Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


def test_with_the_default_settings_the_service_is_never_silent_for_four_minutes() -> None:
    # Gemini (3 tries, 1 s + 2 s apart) then Ollama, with a 10 s intent call, a 10 s rewrite and 5 s
    # of search first. The .NET relay's idle limit defaults to 4 minutes (ADR-010) and must stay
    # above this. M5 added the intent call (it runs before the first event and has the rewrite's
    # limit): the old numbers were 10 + 5 + ... = 228 s and a 230 s ceiling.
    settings = settings_with(
        gemini_api_key="g" * 20,
        llm_model_main="main",
        llm_model_small="small",
        ollama_model="llama",
    )

    assert settings.worst_case_first_token_seconds == 10 + 10 + 5 + 3 * 30 + (1 + 2) + 120
    assert settings.worst_case_first_token_seconds <= 240


def test_the_worst_case_has_no_fallback_term_without_ollama_and_no_retries_without_gemini() -> None:
    only_gemini = settings_with(gemini_api_key="g" * 20, llm_model_main="m", llm_model_small="s")
    only_ollama = settings_with(ollama_model="llama")

    # (M5: the intent call adds one more small-model limit to the silence before the first event.)
    assert only_gemini.worst_case_first_token_seconds == 10 + 10 + 5 + 3 * 30 + 3
    assert only_ollama.worst_case_first_token_seconds == 30 + 30 + 5 + 3 * 120 + 3


def test_the_worst_case_grows_with_the_rewrite_timeout() -> None:
    quick = settings_with(llm_rewrite_timeout_seconds=1)
    slow = settings_with(llm_rewrite_timeout_seconds=60)

    # M5: the intent call and the rewrite share the limit, so each extra second counts twice
    # (this was 59 when only the rewrite ran before the first event).
    assert slow.worst_case_first_token_seconds - quick.worst_case_first_token_seconds == 2 * 59


def test_the_default_ollama_window_fits_the_default_token_budget_with_headroom() -> None:
    settings = settings_with(ollama_model="llama")

    assert settings.budget_total_tokens == 7_700
    assert settings.ollama_num_ctx >= 1.2 * settings.budget_total_tokens


def test_an_ollama_window_smaller_than_the_budget_stops_the_service_from_starting() -> None:
    with pytest.raises(ValidationError, match="OLLAMA_NUM_CTX"):
        settings_with(ollama_model="llama", ollama_num_ctx=8192)


def test_raising_the_budget_without_raising_the_window_is_caught() -> None:
    with pytest.raises(ValidationError, match="OLLAMA_NUM_CTX"):
        settings_with(ollama_model="llama", budget_documents_tokens=9_000)


def test_the_window_is_not_checked_when_there_is_no_ollama_model() -> None:
    settings = settings_with(ollama_num_ctx=2048)

    assert settings.ollama_num_ctx == 2048


@pytest.mark.parametrize("seconds", [0, -1, 61])
def test_a_nonsense_rewrite_timeout_is_rejected(seconds: float) -> None:
    with pytest.raises(ValidationError):
        settings_with(llm_rewrite_timeout_seconds=seconds)


def test_the_rewrite_on_ollama_alone_gets_at_least_thirty_seconds_for_a_cold_model() -> None:
    assert settings_with(ollama_model="llama").rewrite_timeout_seconds == 30
    slower = settings_with(ollama_model="llama", llm_rewrite_timeout_seconds=45)
    assert slower.rewrite_timeout_seconds == 45


def test_the_rewrite_on_gemini_keeps_the_configured_timeout() -> None:
    settings = settings_with(
        gemini_api_key="g" * 20, llm_model_main="m", llm_model_small="s", ollama_model="llama"
    )

    assert settings.rewrite_timeout_seconds == 10
