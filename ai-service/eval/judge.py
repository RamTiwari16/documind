"""The judge of faithfulness and answer relevance (spec 6.20: DeepEval, Gemini or Ollama as judge).

The runner and the metrics know only the `Judge` port, so they are tested with a fake. DeepEval is
the adapter: it is imported only here and only when a judge is built, because it is NOT in the
lock file (it pins `click<8.4` and `rich<15`, which would downgrade packages of the production
image; ADR-021). Its telemetry is switched off before the import. Our `LlmClient` is wrapped as a
DeepEval model, so the judge is the same Gemini (or Ollama) the service uses, with the same
retries, circuit breaker and key handling.
"""

import asyncio
import json
import os
import re
from collections import Counter
from collections.abc import Sequence
from typing import Any, Protocol

from app.adapters.llm.base import LlmClient, LlmMessage, LlmRequest

JUDGE_MAX_OUTPUT_TOKENS = 2048

_FENCE = re.compile(r"^```(?:json)?\s*|\s*```$", re.IGNORECASE)


class Judge(Protocol):
    name: str

    async def faithfulness(
        self, *, question: str, answer: str, contexts: Sequence[str]
    ) -> float | None:
        """0 to 1: how much of the answer the contexts support. None when it could not be scored."""
        ...

    async def relevance(self, *, question: str, answer: str) -> float | None:
        """0 to 1: how well the answer addresses the question. None when it could not be scored."""
        ...


class NullJudge:
    """No judge (`--no-judge`): nothing is scored."""

    name = "none"

    async def faithfulness(
        self, *, question: str, answer: str, contexts: Sequence[str]
    ) -> float | None:
        return None

    async def relevance(self, *, question: str, answer: str) -> float | None:
        return None


def disable_telemetry() -> None:
    """Called before every import of DeepEval: it reports usage unless told not to, and it copies
    every `.env` file it finds into the process environment (the service's own settings loader
    already reads that file; a second reader would also leak it into unrelated code)."""
    os.environ["DEEPEVAL_TELEMETRY_OPT_OUT"] = "YES"
    os.environ["DEEPEVAL_DISABLE_DOTENV"] = "1"


def extract_json(text: str) -> Any:
    """The JSON value in a model reply, with or without a code fence or a sentence around it."""
    cleaned = _FENCE.sub("", text.strip())
    start, end = cleaned.find("{"), cleaned.rfind("}")
    if start < 0 or end < start:
        raise ValueError("the reply holds no JSON object")
    return json.loads(cleaned[start : end + 1])


def make_deepeval_model(llm: LlmClient) -> Any:
    """`llm` as a DeepEval model (imports DeepEval; raises ImportError when it is not installed)."""
    disable_telemetry()
    from deepeval.models import DeepEvalBaseLLM

    class _ClientModel(DeepEvalBaseLLM):
        def __init__(self) -> None:
            self._client = llm
            super().__init__(model=llm.model_for("answer"))

        def load_model(self) -> Any:
            return self._client

        async def a_generate(self, prompt: str, schema: Any = None, **_: Any) -> Any:
            completion = await self._client.complete(
                LlmRequest(
                    task="answer",
                    messages=(LlmMessage("user", prompt),),
                    max_output_tokens=JUDGE_MAX_OUTPUT_TOKENS,
                    temperature=0.0,
                )
            )
            if schema is None:
                return completion.text
            return schema.model_validate(extract_json(completion.text))

        def generate(self, prompt: str, schema: Any = None, **kwargs: Any) -> Any:
            try:
                asyncio.get_running_loop()
            except RuntimeError:
                return asyncio.run(self.a_generate(prompt, schema, **kwargs))
            raise RuntimeError("use a_generate inside a running event loop")

        def get_model_name(self, *args: Any, **kwargs: Any) -> str:
            return f"{self.name} (via DocuMind)"

    return _ClientModel()


class DeepEvalJudge:
    """Faithfulness and answer relevancy from DeepEval, judged by `llm`."""

    name = "deepeval"

    def __init__(self, llm: LlmClient) -> None:
        self._model = make_deepeval_model(llm)
        self.model_name: str = llm.model_for("answer")
        self.failures: Counter[str] = Counter()  # exception type names of scores that failed

    async def faithfulness(
        self, *, question: str, answer: str, contexts: Sequence[str]
    ) -> float | None:
        from deepeval.metrics import FaithfulnessMetric
        from deepeval.test_case import LLMTestCase

        metric = FaithfulnessMetric(model=self._model, include_reason=False, async_mode=True)
        case = LLMTestCase(input=question, actual_output=answer, retrieval_context=list(contexts))
        return await self._score(metric, case)

    async def relevance(self, *, question: str, answer: str) -> float | None:
        from deepeval.metrics import AnswerRelevancyMetric
        from deepeval.test_case import LLMTestCase

        metric = AnswerRelevancyMetric(model=self._model, include_reason=False, async_mode=True)
        case = LLMTestCase(input=question, actual_output=answer)
        return await self._score(metric, case)

    async def _score(self, metric: Any, case: Any) -> float | None:
        try:
            score = await metric.a_measure(case, _show_indicator=False)
        except Exception as exc:
            # A judge that fails scores nothing: the run never counts it as a pass. Only the type
            # name is kept (a message could hold the prompt or the model's text).
            self.failures[type(exc).__name__] += 1
            return None
        return float(score) if score is not None else None
