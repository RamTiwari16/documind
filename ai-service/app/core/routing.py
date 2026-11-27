"""The routing table (spec component 18, M6, ADR-020): which model tier serves which task.

Two tiers, `small` (cheap and fast) and `main` (what the user reads). The default is the spec's
table: the classifier, the follow-up rewrite, the history summary and the tool choice run on the
small model; the answer and the document summary run on the main model. `LLM_ROUTES` (a JSON object
in the environment) overrides single entries, so the model of a task changes without touching code.
An unknown task or an unknown tier is a start-up error, never a silent default.

The table says which MODEL; it does not say how hard to try. "Optional work" (one quick attempt, no
retries, no Ollama) is a fixed property of the four internal tasks (`OPTIONAL_TASKS`), so a wrong
entry cannot make the answer best-effort. The names of the tiers map to model names in the adapters
(`LLM_MODEL_SMALL`, `LLM_MODEL_MAIN`); nothing here knows a model name."""

from collections.abc import Mapping
from dataclasses import dataclass
from types import MappingProxyType
from typing import Final, Literal, cast, get_args

from app.adapters.llm.base import LlmTask

Tier = Literal["small", "main"]

TASKS: Final[tuple[str, ...]] = get_args(LlmTask)
TIERS: Final[tuple[str, ...]] = get_args(Tier)

DEFAULT_TIERS: Final[Mapping[LlmTask, Tier]] = MappingProxyType(
    {
        "intent": "small",
        "rewrite": "small",
        "history_summary": "small",
        "tool_choice": "small",
        "answer": "main",
        "summarize": "main",
    }
)


class RoutingError(ValueError):
    """The routing table is not valid. Names the task or tier that is wrong, nothing else."""


@dataclass(frozen=True, slots=True)
class RoutingTable:
    tiers: Mapping[LlmTask, Tier]

    @classmethod
    def default(cls) -> "RoutingTable":
        return cls(DEFAULT_TIERS)

    @classmethod
    def from_overrides(cls, overrides: Mapping[str, str]) -> "RoutingTable":
        """The default table with `overrides` applied (`{"summarize": "small"}`). Raises
        `RoutingError` for a task or a tier that does not exist."""
        tiers: dict[LlmTask, Tier] = dict(DEFAULT_TIERS)
        for task, tier in overrides.items():
            if task not in TASKS:
                raise RoutingError(f"LLM_ROUTES names a task that does not exist (one of {TASKS})")
            if tier not in TIERS:
                raise RoutingError(
                    f"LLM_ROUTES gives task {task!r} a tier that is not one of {TIERS}"
                )
            tiers[cast(LlmTask, task)] = cast(Tier, tier)
        return cls(MappingProxyType(tiers))

    def tier_for(self, task: LlmTask) -> Tier:
        return self.tiers[task]
