# ADR-020: Model routing table and circuit breaker

- Status: Accepted (M6, merged locally)
- Date: 2026-11-26
- Milestone: M6

## Context

Spec component 18 asks for a routing table in config (`intent`, `rewrite`, `history_summary` to the small model, `qa` and `summarize` to the main model, fallback chain main to Ollama,
the model used recorded per message) and component 17 asks for a circuit breaker on repeated Gemini failures. Before M6 a constant set in the LLM port decided which model served a task, and
a model that kept failing (in M5 `gemini-3.1-flash-lite` answered 503 to everything) cost about four minutes per question before the fallback answered.

## Decision

1. **The routing table is pure code driven by config** (`core/routing.py`): every task maps to a tier, `small` or `main`. The defaults are the spec's table plus `tool_choice` to small. `LLM_ROUTES` (a JSON
   object) overrides single entries; an unknown task or tier stops the service at start-up. The Gemini adapter asks the table for the model of a task, so changing the config changes the routing with no code change.
2. **"Optional work" is not a routing choice.** The four internal tasks (`rewrite`, `intent`, `history_summary`, `tool_choice`) always get one quick attempt, no retries and no Ollama, whatever the table says: a typo
   in `LLM_ROUTES` must not turn the answer into best-effort work.
3. **The fallback chain stays Gemini, then Ollama** (spec). The model that answered is recorded per message (`ChatMessages.Model` and the audit row), as before.
4. **Circuit breaker**, one per (primary or fallback, provider, model), because the free Gemini quota is per model. `LLM_BREAKER_FAILURES` (default 5) consecutive retryable failures open it for
   `LLM_BREAKER_COOLDOWN_SECONDS` (default 60). While open a call skips that provider at once (the next provider answers, or the error is raised with no wait and no retry sleep). After the cooldown exactly one
   trial call is let through: success closes the breaker, failure re-opens it. A safety block is an answer, not a failure: it never counts and resets the run. A call that the **caller's own deadline cancels counts as a
   failure** (review round 1: otherwise a model that only hangs never opens the breaker). The clock is injected. Opening and closing are logged with the provider and model name only.

## Consequences

- With a model that keeps failing the service stops waiting on it after five failures and answers from the fallback within one call, and optional steps go straight to their defaults.
- The breaker state is **per process** (one AI service container): a restart resets it, and it is shared by all users. A user who burns the shared free quota can therefore push everyone's answers to Ollama for the
  cooldown. The user can already exhaust that quota today; the breaker only shortens the effect, and Ollama is local so nothing goes anywhere less private (the output filter, canary check and PII masker still apply).
- A slow call that started before the breaker opened can close it early when it succeeds, or be counted as the failed trial. Rare, and it recovers on its own.
- `LLM_BREAKER_FAILURES=1` is allowed; it is a legal but aggressive setting.

## Alternatives considered

- **A per-user breaker or per-user turn rate limit:** the chat already has a per-user rate limit; the breaker protects the service, not a user.
- **A configurable fallback chain (`LLM_CHAIN`):** nothing needs another order than the spec's; recorded for a later change if a second provider is added.
- **Tying "optional work" to the small tier:** a config typo would change the retry and fallback behaviour of the answer.
