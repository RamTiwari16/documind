"""The smart-turn settings reach the `ChatConfig` (P12): intent confidence, summary size, trigger.

The names, defaults, limits and `.env.example` entries of the settings are pinned in
`test_config_m5.py`; this file only proves the wiring from `Settings` to `ChatConfig`
(`mask_answers` is wired and tested with the PII tests).
"""

from app.chat_composition import build_chat_config
from app.config import Settings
from app.services.chat_orchestrator import ChatConfig
from tests.conftest import TEST_API_KEY


def make_settings(**changes: object) -> Settings:
    return Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


def test_the_chat_config_carries_the_smart_turn_settings() -> None:
    config = build_chat_config(
        make_settings(intent_min_confidence=0.7, summary_top_k=8, summary_trigger_messages=16)
    )

    assert isinstance(config, ChatConfig)
    assert config.intent_min_confidence == 0.7
    assert config.summary_top_k == 8
    assert config.summary_trigger_messages == 16


def test_the_default_settings_give_the_default_smart_turn_config() -> None:
    config = build_chat_config(make_settings())

    assert config.intent_min_confidence == ChatConfig().intent_min_confidence == 0.5
    assert config.summary_top_k == ChatConfig().summary_top_k == 10
    assert config.summary_trigger_messages == ChatConfig().summary_trigger_messages == 12
