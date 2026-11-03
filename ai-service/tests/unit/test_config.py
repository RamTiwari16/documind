from pathlib import Path

import pytest
from pydantic import ValidationError

from app.config import Settings
from tests.conftest import TEST_API_KEY

AI_SERVICE_ROOT = Path(__file__).resolve().parents[2]


def _env_example_values() -> dict[str, str]:
    lines = (AI_SERVICE_ROOT / ".env.example").read_text(encoding="utf-8").splitlines()
    return {
        line.split("=", 1)[0].strip(): line.split("=", 1)[1].strip()
        for line in lines
        if line.strip() and not line.lstrip().startswith("#") and "=" in line
    }


def test_settings_are_read_from_environment_variables(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", TEST_API_KEY)
    monkeypatch.setenv("LOG_LEVEL", "DEBUG")

    settings = Settings(_env_file=None)

    assert settings.internal_api_key.get_secret_value() == TEST_API_KEY
    assert settings.log_level == "DEBUG"


def test_internal_api_key_has_no_default(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("INTERNAL_API_KEY", raising=False)

    with pytest.raises(ValidationError):
        Settings(_env_file=None)


def test_an_empty_internal_api_key_is_treated_as_missing(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", "")

    with pytest.raises(ValidationError):
        Settings(_env_file=None)


def test_a_short_internal_api_key_is_rejected_without_echoing_it() -> None:
    weak_key = "short-but-secret"

    with pytest.raises(ValidationError) as error:
        Settings(_env_file=None, internal_api_key=weak_key)

    assert weak_key not in str(error.value)


def test_gemini_api_key_is_optional_and_empty_by_default(settings: Settings) -> None:
    assert settings.gemini_api_key is None


def test_secrets_are_masked_in_repr(settings: Settings) -> None:
    assert TEST_API_KEY not in repr(settings)
    assert TEST_API_KEY not in str(settings)


def test_every_setting_is_documented_in_env_example() -> None:
    expected = {name.upper() for name in Settings.model_fields}

    documented = set(_env_example_values())

    assert expected <= documented, f"missing in .env.example: {sorted(expected - documented)}"


def test_env_example_ships_secrets_empty_so_nothing_starts_with_a_public_secret() -> None:
    values = _env_example_values()

    assert values["GEMINI_API_KEY"] == ""
    assert values["INTERNAL_API_KEY"] == ""
