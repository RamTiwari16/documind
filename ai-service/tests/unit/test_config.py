from pathlib import Path

import pytest
from pydantic import ValidationError

from app.config import Settings

AI_SERVICE_ROOT = Path(__file__).resolve().parents[2]


def _env_example_values() -> dict[str, str]:
    lines = (AI_SERVICE_ROOT / ".env.example").read_text(encoding="utf-8").splitlines()
    return {
        line.split("=", 1)[0].strip(): line.split("=", 1)[1].strip()
        for line in lines
        if line.strip() and not line.lstrip().startswith("#") and "=" in line
    }


def test_settings_are_read_from_environment_variables(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("INTERNAL_API_KEY", "from-env")
    monkeypatch.setenv("LOG_LEVEL", "DEBUG")

    settings = Settings(_env_file=None)

    assert settings.internal_api_key.get_secret_value() == "from-env"
    assert settings.log_level == "DEBUG"


def test_internal_api_key_has_no_default(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("INTERNAL_API_KEY", raising=False)

    with pytest.raises(ValidationError):
        Settings(_env_file=None)


def test_gemini_api_key_is_optional_and_empty_by_default(settings: Settings) -> None:
    assert settings.gemini_api_key is None


def test_secrets_are_masked_in_repr(settings: Settings) -> None:
    assert "test-internal-key" not in repr(settings)
    assert "test-internal-key" not in str(settings)


def test_every_setting_is_documented_in_env_example() -> None:
    expected = {name.upper() for name in Settings.model_fields}

    documented = set(_env_example_values())

    assert expected <= documented, f"missing in .env.example: {sorted(expected - documented)}"


def test_env_example_contains_no_real_secret_values() -> None:
    values = _env_example_values()

    assert values["GEMINI_API_KEY"] == ""
    assert values["INTERNAL_API_KEY"].startswith("change-me")
