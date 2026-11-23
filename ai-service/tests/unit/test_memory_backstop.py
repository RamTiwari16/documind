"""The memory backstop (F5, R2) and the UTF-16 caps (R4).

`decide_memory` refuses, with the PII verdict (same fixed reply, flag `memory_rejected_pii`), a text
that holds a run of ten or more digits (after single spaces and hyphens between digits are removed)
or a credential statement (password, passcode, pin, otp, cvv, api key, secret, token followed
within about twenty characters by `is`, `:`, `=` or a run of digits). The .NET API repeats the same
rules; `tests/memory_samples.py` is the list both sides test against.

R4: .NET measures `string.Length` in UTF-16 code units, so the 200-character memory and the
4,000-character summary are measured in code units here too.
"""

import json

import pytest

from app.adapters.llm.fake import FakeLlmClient, reply
from app.core.memory_rules import (
    MAX_MEMORY_CHARS,
    MemoryVerdict,
    decide_memory,
    is_sensitive,
)
from app.core.prompt_builder import PromptBuilder
from app.core.summary import refresh_summary
from app.core.text import cap_utf16, utf16_length
from tests.chat_helpers import conversation_of
from tests.fakes import RegexPiiDetector
from tests.memory_samples import ACCEPTED_SAMPLES, REFUSED_SAMPLES

PII = RegexPiiDetector()  # finds e-mail, a 12-digit number and a PAN shape: nothing else


def decide(text: str):  # type: ignore[no-untyped-def]
    return decide_memory(question="Remember " + text, proposed=text, existing=(), pii=PII)


@pytest.mark.parametrize("text", REFUSED_SAMPLES)
def test_a_sensitive_text_is_refused_with_the_pii_verdict(text: str) -> None:
    assert is_sensitive(text) is True
    decision = decide(text)

    assert decision.verdict is MemoryVerdict.PII
    assert decision.text == ""


@pytest.mark.parametrize("text", ACCEPTED_SAMPLES)
def test_an_ordinary_preference_is_not_sensitive(text: str) -> None:
    assert is_sensitive(text) is False
    assert decide(text).verdict is MemoryVerdict.SAVE


def test_nine_digits_are_fine_and_ten_are_not() -> None:
    assert is_sensitive("order 123456789") is False
    assert is_sensitive("order 1234567890") is True
    assert is_sensitive("order 12345 6789") is False
    assert is_sensitive("order 12345 67890") is True


def test_a_double_space_or_a_dot_breaks_a_digit_run() -> None:
    # Only single spaces and hyphens between digits are removed.
    assert is_sensitive("1234  5678  90") is False
    assert is_sensitive("1234.5678.90") is False


def test_a_credential_word_far_from_its_value_is_not_a_statement() -> None:
    assert is_sensitive("a token of thanks for the helpful and very kind team") is False
    assert is_sensitive("I want the password policy summarised") is False


def test_the_credential_check_ignores_case() -> None:
    assert is_sensitive("MY PASSWORD IS X") is True
    assert is_sensitive("My Api Key is X") is True


def test_the_question_is_not_judged_only_the_text_that_would_be_saved() -> None:
    decision = decide_memory(
        question="Remember I like tables. My pin is 1234",
        proposed="I like tables.",
        existing=(),
        pii=PII,
    )

    assert decision.verdict is MemoryVerdict.SAVE
    assert decision.text == "I like tables"


def test_a_derived_text_with_a_credential_is_refused() -> None:
    decision = decide_memory(
        question="Remember my pin is 1234", proposed="The user has a pin", existing=(), pii=PII
    )

    assert decision.verdict is MemoryVerdict.PII


# ---- R4: UTF-16 code units ----------------------------------------------------------------------

EMOJI = "\U0001f600"


def test_a_code_point_outside_the_basic_plane_counts_as_two_units() -> None:
    assert utf16_length("a") == 1
    assert utf16_length(EMOJI) == 2
    assert utf16_length("a" + EMOJI + "ह") == 4


def test_cap_utf16_never_splits_a_pair_and_keeps_short_text() -> None:
    assert cap_utf16("abc", 10) == "abc"
    assert cap_utf16(EMOJI * 3, 5) == EMOJI * 2
    assert utf16_length(cap_utf16(EMOJI * 10, 7)) <= 7
    assert cap_utf16("abcdef", 4) == "abcd"


def test_a_memory_of_one_hundred_emoji_is_too_long_although_it_has_one_hundred_code_points() -> (
    None
):
    text = EMOJI * 101  # 101 code points, 202 UTF-16 units

    decision = decide(text)

    assert len(text) <= MAX_MEMORY_CHARS < utf16_length(text)
    assert decision.verdict is MemoryVerdict.TOO_LONG


def test_a_memory_of_exactly_two_hundred_units_is_saved() -> None:
    text = EMOJI * 100  # 200 UTF-16 units

    decision = decide(text)

    assert decision.verdict is MemoryVerdict.SAVE
    assert utf16_length(decision.text) == MAX_MEMORY_CHARS


async def test_a_summary_is_capped_in_utf16_units_not_code_points() -> None:
    long_summary = EMOJI * 3_000  # 3,000 code points, 6,000 UTF-16 units
    llm = FakeLlmClient([reply(json.dumps({"summary": long_summary}))])
    messages = [
        # `conversation_of` gives plain role/content pairs; make them HistoryMessage objects
    ]
    from app.core.chat_models import HistoryMessage

    messages = [HistoryMessage(role=r, content=c) for r, c in conversation_of(14)]

    outcome = await refresh_summary(
        llm=llm, prompts=PromptBuilder(), previous=None, messages=messages
    )

    assert outcome.text is not None
    assert utf16_length(outcome.text) <= 4_000
    assert len(outcome.text) < 4_000  # a code-point cap would have let 4,000 code points through
