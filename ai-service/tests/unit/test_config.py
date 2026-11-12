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


def test_the_ingestion_settings_have_safe_defaults(settings: Settings) -> None:
    assert settings.chunk_target_tokens == 500
    assert settings.chunk_overlap_ratio == 0.15
    assert settings.embedding_backend == "e5"
    assert settings.embedding_model == "intfloat/multilingual-e5-small"
    assert settings.qdrant_collection == "documind_chunks"
    assert str(settings.files_root).replace("\\", "/").endswith("data/files")
    assert settings.rabbitmq_user is None
    assert (
        settings.rabbitmq_password is None
    )  # no guest/guest: the worker refuses to start without a login


@pytest.mark.parametrize(
    "changes",
    [
        {"chunk_target_tokens": 501},
        {"chunk_target_tokens": 10},
        {"chunk_overlap_ratio": 0.5},
        {"chunk_overlap_ratio": -0.1},
        {"embedding_backend": "openai"},
        {"embedding_batch_size": 0},
        {"rabbitmq_port": 70000},
        {"max_pdf_pages": 0},
    ],
)
def test_nonsense_ingestion_settings_are_rejected(changes: dict[str, object]) -> None:
    with pytest.raises(ValidationError):
        Settings(_env_file=None, internal_api_key=TEST_API_KEY, **changes)  # type: ignore[arg-type]


def test_broker_and_qdrant_secrets_are_masked_in_repr() -> None:
    settings = Settings(
        _env_file=None,
        internal_api_key=TEST_API_KEY,
        rabbitmq_password="broker-secret-123",  # type: ignore[arg-type]
        qdrant_api_key="qdrant-secret-456",  # type: ignore[arg-type]
    )

    assert "broker-secret-123" not in repr(settings)
    assert "qdrant-secret-456" not in repr(settings)


def test_env_example_ships_the_new_secrets_empty() -> None:
    values = _env_example_values()

    assert values["RABBITMQ_USER"] == ""
    assert values["RABBITMQ_PASSWORD"] == ""
    assert values["QDRANT_API_KEY"] == ""
