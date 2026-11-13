import pytest

from app.core.text import scrub_surrogates


def test_a_lone_high_or_low_surrogate_becomes_a_replacement_character() -> None:
    assert scrub_surrogates("a\ud800b\udfffc") == "a�b�c"


@pytest.mark.parametrize("text", ["", "plain", "छु", "\U0001f4c4 \U00020bb7"])
def test_ordinary_and_astral_text_is_left_alone(text: str) -> None:
    assert scrub_surrogates(text) == text


def test_the_result_can_always_be_encoded_as_utf8() -> None:
    scrub_surrogates("x\ud800 y\udbff z").encode("utf-8")
