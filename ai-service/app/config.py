from pathlib import Path
from typing import Literal

from pydantic import Field, SecretStr, field_validator, model_validator
from pydantic_settings import BaseSettings, SettingsConfigDict

from app.core.routing import RoutingTable

_COMMON = SettingsConfigDict(
    env_file=".env",
    env_file_encoding="utf-8",
    env_ignore_empty=True,
    extra="ignore",
    hide_input_in_errors=True,
)


CONTEXT_HEADROOM = 1.2  # the token estimate is rough: Ollama's window must beat the budget by 20%
EMBED_AND_SEARCH_ALLOWANCE_SECONDS = 5.0  # embedding the question and one Qdrant search
# The .NET relay gives up on a silent AI service after this long (`AiService__StreamIdleTimeout`,
# default 5 minutes since M6: the tool loop adds a model call before the first event; ADR-010).
STREAM_IDLE_LIMIT_SECONDS = 300.0
# A local model that has to load first is slow to answer: its small-model steps (classifier,
# rewrite, summary) get at least this long.
OLLAMA_REWRITE_MIN_SECONDS = 30.0


class Settings(BaseSettings):
    """Configuration of the AI service (the HTTP container). Every field must also appear in
    `.env.example`.

    The ingestion worker has its own `WorkerSettings`: it parses untrusted files, so it must not be
    handed the Gemini key or the internal API key just because they live in the same class."""

    model_config = _COMMON

    # The only authentication between the .NET API and this service: refuse short keys.
    internal_api_key: SecretStr = Field(min_length=32)
    gemini_api_key: SecretStr | None = None
    log_level: Literal["DEBUG", "INFO", "WARNING", "ERROR", "CRITICAL"] = "INFO"

    # --- Models (spec 3: names come from configuration only; there is no default in the code) ---
    # With a Gemini key set, both names are required: the service refuses to start without them.
    llm_model_main: str | None = Field(default=None, min_length=1)  # the answer
    # The small model does the cheap internal steps: the intent classifier, the follow-up rewrite
    # and the history summary.
    llm_model_small: str | None = Field(default=None, min_length=1)
    llm_temperature: float = Field(default=0.2, ge=0.0, le=2.0)
    # Thinking tokens count against the answer budget on models that think; unset = the model's own
    # default, 0 = off where the model allows it, -1 = automatic.
    llm_thinking_budget: int | None = Field(default=None, ge=-1)
    # A call that sends nothing for this long counts as a timeout (retried before the first token).
    llm_timeout_seconds: float = Field(default=30.0, gt=0.0)
    # Retries of the primary model before the first token (spec: max 2), then the local fallback.
    llm_max_retries: int = Field(default=2, ge=0, le=2)
    llm_backoff_base_seconds: float = Field(default=1.0, ge=0.0)
    llm_backoff_cap_seconds: float = Field(default=8.0, ge=0.0)
    # The small-model steps (intent, follow-up rewrite, history summary) are optional, so each gets
    # ONE deadline of this length on the primary model only (no Ollama). Inside it a transient error
    # is retried once and an unusable JSON reply is asked for once more (up to three calls, never
    # more time): a slow one must not eat the time the answer needs.
    llm_rewrite_timeout_seconds: float = Field(default=10.0, gt=0.0, le=60.0)
    # --- Routing table and circuit breaker (M6, ADR-020) ---
    # A JSON object that overrides single entries of the routing table, for example
    # {"summarize": "small"}. Tasks: answer, summarize, rewrite, intent, history_summary,
    # tool_choice;
    # tiers: small, main. An unknown task or tier stops the service at start-up. Empty = the
    # default.
    llm_routes: dict[str, str] = Field(default_factory=dict)
    # This many consecutive retryable failures of one model open its breaker; while it is open the
    # model is skipped at once (no call, no wait) for the cooldown, then one trial call decides.
    llm_breaker_failures: int = Field(default=5, ge=1)
    llm_breaker_cooldown_seconds: float = Field(default=60.0, gt=0.0)

    # Ollama: the offline model and the fallback when Gemini fails. No model = no fallback.
    ollama_url: str = "http://localhost:11434"
    ollama_model: str | None = Field(default=None, min_length=1)
    ollama_timeout_seconds: float = Field(default=120.0, gt=0.0)
    # Ollama drops the OLDEST tokens of a prompt longer than this, which is the system prompt. The
    # default fits the default token budget below with room to spare (checked at start-up).
    ollama_num_ctx: int = Field(default=12288, ge=2048, le=131072)

    # --- Tools (M6, spec 5.2) ---
    # The .NET API that runs the tools (`POST {base}/internal/tools/{name}`). Empty = no tools:
    # every
    # turn goes the M5 way. The internal API key above authenticates the call; the context token
    # (sent by .NET with each question) says which user and chat it is for.
    tools_base_url: str | None = Field(default=None, min_length=1)
    # The spec's limits: ten seconds per tool call, three tool iterations per question.
    tool_timeout_seconds: float = Field(default=10.0, gt=0.0, le=10.0)
    tool_max_iterations: int = Field(default=3, ge=1, le=3)

    # --- Retrieval (spec component 2) ---
    retrieval_top_k: int = Field(default=6, ge=1, le=20)
    # Cosine similarity a chunk needs to count as relevant. e5 vectors sit in a narrow high band
    # (unrelated text scores about 0.7), so this is high. The M7 evaluation swept 0.70 to 0.90 on a
    # small fictional corpus and kept 0.78 (ADR-021); measure on real documents before changing it.
    retrieval_score_threshold: float = Field(default=0.78, ge=0.0, le=1.0)
    qdrant_url: str = "http://localhost:6333"
    # Use Qdrant's read-only key here if you configured one: this service only searches.
    qdrant_api_key: SecretStr | None = None
    qdrant_collection: str = Field(default="documind_chunks", min_length=1)
    # "e5" is the real local model (needs the `embeddings` extra and a downloaded model); "fake"
    # gives deterministic vectors for tests and trying the service: never real documents.
    embedding_backend: Literal["e5", "fake"] = "e5"
    embedding_model: str = "intfloat/multilingual-e5-small"

    # --- Smart turn (M5) ---
    # The classifier's label is trusted only at or above this confidence; below it the question is
    # treated as a question about the documents.
    intent_min_confidence: float = Field(default=0.5, ge=0.0, le=1.0)
    # A "summarise ..." request reads this many chunks (a question reads RETRIEVAL_TOP_K).
    summary_top_k: int = Field(default=10, ge=1, le=50)
    # The older part of a chat is summarised once more than this many messages are not covered by
    # the summary yet. The .NET API sends at most 20 messages, so a higher value never triggers.
    summary_trigger_messages: int = Field(default=12, ge=1, le=20)
    # Aadhaar, PAN, e-mail and phone numbers in an answer become placeholders (ADR-018). Log lines
    # are always masked: this switch is for answers only.
    pii_mask_answers: bool = True

    # --- Token budget (spec component 11), in estimated tokens ---
    budget_system_tokens: int = Field(default=800, ge=100)
    budget_user_context_tokens: int = Field(default=200, ge=50)
    budget_memories_tokens: int = Field(default=200, ge=0)
    budget_history_tokens: int = Field(default=1_500, ge=0)
    budget_documents_tokens: int = Field(default=4_000, ge=0)
    budget_answer_tokens: int = Field(default=1_000, ge=64)

    @field_validator("ollama_url", "qdrant_url", "tools_base_url")
    @classmethod
    def _http_url(cls, value: str | None) -> str | None:
        if value is None:
            return None
        if not value.startswith(("http://", "https://")):
            raise ValueError("must start with http:// or https://")
        return value.rstrip("/")

    @model_validator(mode="after")
    def _gemini_needs_model_names(self) -> "Settings":
        # No fallback to a hard-coded model: a key without model names would fail on the first
        # question, so it fails at start-up instead (the message never contains the key).
        key = self.gemini_api_key.get_secret_value() if self.gemini_api_key else ""
        if key and not (self.llm_model_main and self.llm_model_small):
            raise ValueError(
                "LLM_MODEL_MAIN and LLM_MODEL_SMALL must be set when GEMINI_API_KEY is set"
            )
        if self.llm_backoff_cap_seconds < self.llm_backoff_base_seconds:
            raise ValueError("LLM_BACKOFF_CAP_SECONDS must not be below LLM_BACKOFF_BASE_SECONDS")
        RoutingTable.from_overrides(self.llm_routes)  # an unknown task or tier: refuse to start
        if self.ollama_model and self.ollama_num_ctx < self.budget_total_tokens * CONTEXT_HEADROOM:
            # Ollama silently drops the oldest tokens, which is the system prompt with the rules.
            raise ValueError(
                "OLLAMA_NUM_CTX must be at least "
                f"{CONTEXT_HEADROOM} times the sum of the BUDGET_* settings "
                f"({self.budget_total_tokens} tokens)"
            )
        return self

    @property
    def budget_total_tokens(self) -> int:
        return (
            self.budget_system_tokens
            + self.budget_user_context_tokens
            + self.budget_memories_tokens
            + self.budget_history_tokens
            + self.budget_documents_tokens
            + self.budget_answer_tokens
        )

    @property
    def routing(self) -> RoutingTable:
        """The routing table: the default with `LLM_ROUTES` applied."""
        return RoutingTable.from_overrides(self.llm_routes)

    @property
    def rewrite_timeout_seconds(self) -> float:
        """The time limit of each small-model step (classifier, rewrite, history summary):
        `LLM_REWRITE_TIMEOUT_SECONDS`, but not under 30 s when they run on Ollama (no Gemini key),
        whose first call may have to load the model."""
        has_gemini = bool(self.gemini_api_key and self.gemini_api_key.get_secret_value())
        if has_gemini or not self.ollama_model:
            return self.llm_rewrite_timeout_seconds
        return max(self.llm_rewrite_timeout_seconds, OLLAMA_REWRITE_MIN_SECONDS)

    @property
    def worst_case_first_token_seconds(self) -> float:
        """The longest the service can stay silent before its first SSE event (`meta`), when every
        model call takes as long as it is allowed to: the intent classifier and the rewrite (one
        quick attempt each, and the first tool choice when `TOOLS_BASE_URL` is set), the embedding
        and search (allowance), then the answer on the primary model (attempts, backoff) and on the
        fallback. The .NET relay's idle timeout must be longer than this (ADR-010)."""
        has_gemini = bool(self.gemini_api_key and self.gemini_api_key.get_secret_value())
        primary_timeout = self.llm_timeout_seconds if has_gemini else self.ollama_timeout_seconds
        attempts = 1 + self.llm_max_retries if (has_gemini or self.ollama_model) else 0
        backoff = sum(
            min(self.llm_backoff_cap_seconds, self.llm_backoff_base_seconds * 2.0**attempt)
            for attempt in range(max(0, attempts - 1))
        )
        fallback = self.ollama_timeout_seconds if has_gemini and self.ollama_model else 0.0
        # The classifier and the rewrite run side by side (ADR-023), but the worst case is still two
        # calls in a row (the rewrite is asked for again after a breaker trial); each has the
        # small-model time limit. With tools configured a first tool choice sits between them: when
        # it ends in "no tool" (or fails) no `tool` event has been sent yet, so nothing resets the
        # relay's timer. Once a tool event has been sent every later gap is shorter than this (the
        # loop sends one at every step: `tests/unit/test_tool_gap_bound.py`).
        small_model_calls = (3 if self.tools_base_url else 2) * self.rewrite_timeout_seconds
        return (
            small_model_calls
            + EMBED_AND_SEARCH_ALLOWANCE_SECONDS
            + attempts * primary_timeout
            + backoff
            + fallback
        )


class WorkerSettings(BaseSettings):
    """Configuration of the ingestion worker (`ai-worker`). Documented in `worker.env.example`.

    There is deliberately no field for the Gemini key or the internal API key: the worker never
    needs them, and a compromised PDF parser must not find them in its environment."""

    model_config = _COMMON

    log_level: Literal["DEBUG", "INFO", "WARNING", "ERROR", "CRITICAL"] = "INFO"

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
    # Parsing runs in a child process that is killed when it takes longer than this (pypdf is slow
    # on hostile files) or grows past the memory cap (0 = no cap; Linux only).
    pdf_timeout_seconds: float = Field(default=60.0, gt=0.0)
    pdf_memory_limit_mb: int = Field(default=2048, ge=0)

    # Retries of a failing message: the delay doubles from the base up to the cap (3 attempts).
    retry_base_seconds: float = Field(default=2.0, ge=0.0)
    retry_cap_seconds: float = Field(default=30.0, ge=0.0)
    # How long a stopping worker waits for the message it is working on.
    shutdown_grace_seconds: float = Field(default=30.0, ge=0.0)
