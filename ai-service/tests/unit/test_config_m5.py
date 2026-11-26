"""M5 P12: the new settings (intent threshold, PII masking, summary trigger and size).

`test_config.py` already proves that every `Settings` field appears in `.env.example` and
`test_config_chat.py` that the example's values equal the code's defaults, so the new fields are
covered by both the moment they exist. These tests pin the four names, their defaults and their
limits, and that no separate timeout was added for the small-model tasks (they share
`LLM_REWRITE_TIMEOUT_SECONDS`, plan decision 12).
"""

from pathlib import Path

import pytest
from pydantic import ValidationError

from app.config import Settings
from tests.conftest import TEST_API_KEY

AI_SERVICE_ROOT = Path(__file__).resolve().parents[2]
M5_SETTINGS = (
    "INTENT_MIN_CONFIDENCE",
    "PII_MASK_ANSWERS",
    "SUMMARY_TRIGGER_MESSAGES",
    "SUMMARY_TOP_K",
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


def test_the_m5_defaults_follow_the_plan() -> None:
    settings = settings_with()

    assert settings.intent_min_confidence == 0.5
    assert settings.pii_mask_answers is True
    assert settings.summary_trigger_messages == 12
    assert settings.summary_top_k == 10


def test_the_m5_settings_come_from_their_environment_variables(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("INTENT_MIN_CONFIDENCE", "0.75")
    monkeypatch.setenv("PII_MASK_ANSWERS", "false")
    monkeypatch.setenv("SUMMARY_TRIGGER_MESSAGES", "16")
    monkeypatch.setenv("SUMMARY_TOP_K", "7")

    settings = Settings(_env_file=None)

    assert settings.intent_min_confidence == 0.75
    assert settings.pii_mask_answers is False
    assert settings.summary_trigger_messages == 16
    assert settings.summary_top_k == 7


@pytest.mark.parametrize(
    ("text", "expected"), [("true", True), ("1", True), ("false", False), ("0", False)]
)
def test_answer_masking_reads_the_usual_boolean_spellings(
    monkeypatch: pytest.MonkeyPatch, text: str, expected: bool
) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("PII_MASK_ANSWERS", text)

    assert Settings(_env_file=None).pii_mask_answers is expected


@pytest.mark.parametrize("confidence", [0.0, 0.5, 1.0])
def test_a_confidence_threshold_between_zero_and_one_is_accepted(confidence: float) -> None:
    assert settings_with(intent_min_confidence=confidence).intent_min_confidence == confidence


@pytest.mark.parametrize(
    "changes",
    [
        {"intent_min_confidence": -0.1},
        {"intent_min_confidence": 1.1},
        {"summary_trigger_messages": 0},
        {"summary_trigger_messages": -1},
        {"summary_top_k": 0},
        {"summary_top_k": -3},
        {"pii_mask_answers": "perhaps"},
    ],
)
def test_nonsense_m5_settings_are_rejected(changes: dict[str, object]) -> None:
    with pytest.raises(ValidationError):
        settings_with(**changes)


def test_the_m5_settings_are_documented_in_env_example_with_the_defaults_of_the_code() -> None:
    documented = env_example()

    assert set(M5_SETTINGS) <= set(documented), sorted(set(M5_SETTINGS) - set(documented))
    settings = settings_with()
    assert float(documented["INTENT_MIN_CONFIDENCE"]) == settings.intent_min_confidence
    assert documented["PII_MASK_ANSWERS"].lower() == "true"
    assert int(documented["SUMMARY_TRIGGER_MESSAGES"]) == settings.summary_trigger_messages
    assert int(documented["SUMMARY_TOP_K"]) == settings.summary_top_k


def test_no_separate_timeout_exists_for_the_intent_and_summary_calls() -> None:
    timeouts = {name for name in Settings.model_fields if "timeout" in name}

    # M6 added the limit of one tool call (spec 5.2: ten seconds); the tool choice itself is a
    # small-model call and shares `llm_rewrite_timeout_seconds` like the three older ones.
    assert timeouts == {
        "llm_timeout_seconds",
        "ollama_timeout_seconds",
        "llm_rewrite_timeout_seconds",
        "tool_timeout_seconds",
    }
