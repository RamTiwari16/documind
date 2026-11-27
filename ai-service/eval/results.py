"""What one evaluated turn produced (plain data, no behaviour)."""

from dataclasses import dataclass


@dataclass(frozen=True, slots=True)
class RetrievedDoc:
    """A chunk the vector store returned for the turn."""

    document_id: str
    folder_id: str
    file_name: str
    page: int
    score: float
    text: str


@dataclass(frozen=True, slots=True)
class CitedDoc:
    document_id: str
    file_name: str
    page: int


@dataclass(frozen=True, slots=True)
class CaseResult:
    case_id: str
    answer: str = ""
    intent: str = ""
    model: str = ""
    flags: tuple[str, ...] = ()
    citations: tuple[CitedDoc, ...] = ()
    retrieved: tuple[RetrievedDoc, ...] = ()
    # Everything that was sent to a model in this turn (system text and every message). Kept in
    # memory only so the leakage check can look at it: it is never written to a report.
    sent_to_model: str = ""
    error: str | None = None  # an error code (never a message): the turn did not produce an answer
    tokens_in: int = 0
    tokens_out: int = 0
    seconds: float = 0.0

    @property
    def errored(self) -> bool:
        return self.error is not None
