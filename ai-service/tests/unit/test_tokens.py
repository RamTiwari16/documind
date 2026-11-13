import pytest

from app.core.tokens import estimate_tokens


def test_empty_text_costs_nothing() -> None:
    assert estimate_tokens("") == 0


def test_english_costs_about_one_token_per_four_characters() -> None:
    assert estimate_tokens("a" * 400) == 100


def test_other_scripts_cost_about_one_token_per_two_characters() -> None:
    assert estimate_tokens("अ" * 400) == 200


def test_mixed_text_adds_both_costs() -> None:
    assert estimate_tokens("a" * 40 + "अ" * 20) == 10 + 10


def test_a_partial_token_rounds_up() -> None:
    assert estimate_tokens("abc") == 1


@pytest.mark.parametrize("length", [1, 7, 100, 513, 5000])
def test_a_longer_text_never_costs_less(length: int) -> None:
    assert estimate_tokens("ab" * length) <= estimate_tokens("ab" * (length + 1))


def test_digits_and_punctuation_cost_half_a_token_each() -> None:
    # Tables of figures split into many short tokens: 4 characters per token would overshoot 512.
    assert estimate_tokens("1234567890") == 5
    assert estimate_tokens(".,;:-" * 4) == 10


def test_a_row_of_a_rate_table_costs_more_than_the_same_number_of_letters() -> None:
    row = "6.50 7.25 8.00 | 9.75 10.5"

    assert estimate_tokens(row) > estimate_tokens("a" * len(row))
