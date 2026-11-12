from pathlib import Path
from typing import Literal

from pydantic import Field, SecretStr
from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    """Runtime configuration. Every field must also appear in `.env.example`."""

    model_config = SettingsConfigDict(
        env_file=".env",
        env_file_encoding="utf-8",
        env_ignore_empty=True,
        extra="ignore",
        hide_input_in_errors=True,
    )

    # The only authentication between the .NET API and this service: refuse short keys.
    internal_api_key: SecretStr = Field(min_length=32)
    gemini_api_key: SecretStr | None = None
    log_level: Literal["DEBUG", "INFO", "WARNING", "ERROR", "CRITICAL"] = "INFO"

    # --- ingestion worker (ai-worker only; the API container does not need these) ---
    rabbitmq_host: str = "localhost"
    rabbitmq_port: int = Field(default=5672, ge=1, le=65535)
    # No defaults for the login: the worker refuses to start without them (no "guest/guest").
    rabbitmq_user: str | None = None
    rabbitmq_password: SecretStr | None = None
    rabbitmq_vhost: str = "/"

    qdrant_url: str = "http://localhost:6333"
    qdrant_api_key: SecretStr | None = None
    qdrant_collection: str = Field(default="documind_chunks", min_length=1)

    # "e5" is the real local model (needs the `embeddings` extra). "fake" gives deterministic
    # vectors without a model download: for tests and trying the pipeline, never real documents.
    embedding_backend: Literal["e5", "fake"] = "e5"
    embedding_model: str = "intfloat/multilingual-e5-small"
    embedding_batch_size: int = Field(default=32, ge=1, le=256)

    # Read-only mount of the uploads; the API writes `{folder}/{random}.pdf` below it.
    files_root: Path = Path("/data/files")
    # Chunks of about this many estimated tokens; e5 reads at most 512, so the ceiling is 500.
    chunk_target_tokens: int = Field(default=500, ge=50, le=500)
    chunk_overlap_ratio: float = Field(default=0.15, ge=0.0, lt=0.5)
    max_file_bytes: int = Field(default=25 * 1024 * 1024, ge=1024)
    max_pdf_pages: int = Field(default=500, ge=1)
    max_pdf_chars: int = Field(default=5_000_000, ge=1000)

    # Retries of a failing message: the delay doubles from the base up to the cap (3 attempts).
    retry_base_seconds: float = Field(default=2.0, ge=0.0)
    retry_cap_seconds: float = Field(default=30.0, ge=0.0)
    # How long a stopping worker waits for the message it is working on.
    shutdown_grace_seconds: float = Field(default=30.0, ge=0.0)
