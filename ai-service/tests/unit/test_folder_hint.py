"""The folder hint (P4, spec component 10): it may only narrow the search, never widen it.

`resolve_folder_hint` matches the classifier's `folder` string (casefolded, as a whole name or a
substring, never as a pattern) against the names of the folders the caller may read, and returns
the folders to search: a subset of `allowed_folder_ids`, always.
"""

import random
import uuid

import pytest

from app.core.chat_models import FolderInfo
from app.core.intent import resolve_folder_hint

HR = uuid.UUID("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
FINANCE = uuid.UUID("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")
LEGAL = uuid.UUID("cccccccc-cccc-4ccc-8ccc-cccccccccccc")
HR_ARCHIVE = uuid.UUID("dddddddd-dddd-4ddd-8ddd-dddddddddddd")

FOLDERS = [
    FolderInfo(id=HR, name="HR Policies"),
    FolderInfo(id=FINANCE, name="Finance"),
    FolderInfo(id=LEGAL, name="Legal"),
]


def resolve(hint: str, *, allowed: list[uuid.UUID], folders: list[FolderInfo] | None = None):  # type: ignore[no-untyped-def]
    return resolve_folder_hint(
        hint=hint, folders=FOLDERS if folders is None else folders, allowed_folder_ids=allowed
    )


# ---- narrowing ---------------------------------------------------------------------------------


def test_a_hint_that_names_a_readable_folder_narrows_the_search_to_it() -> None:
    result = resolve("Finance", allowed=[HR, FINANCE])

    assert result.folder_ids == [FINANCE]
    assert result.flag == "folder_hint_applied"


@pytest.mark.parametrize("hint", ["finance", "FINANCE", "  Finance  ", "fiNaNce"])
def test_the_match_ignores_case_and_surrounding_spaces(hint: str) -> None:
    result = resolve(hint, allowed=[HR, FINANCE])

    assert result.folder_ids == [FINANCE]
    assert result.flag == "folder_hint_applied"


def test_a_part_of_a_folder_name_is_enough() -> None:
    result = resolve("policies", allowed=[HR, FINANCE])

    assert result.folder_ids == [HR]
    assert result.flag == "folder_hint_applied"


def test_a_hint_that_fits_several_readable_folders_keeps_all_of_them() -> None:
    folders = [
        FolderInfo(id=HR, name="HR Policies"),
        FolderInfo(id=FINANCE, name="Finance Policies"),
        FolderInfo(id=LEGAL, name="Legal"),
    ]

    result = resolve("policies", allowed=[HR, FINANCE, LEGAL], folders=folders)

    assert set(result.folder_ids) == {HR, FINANCE}
    assert result.flag == "folder_hint_applied"


def test_a_hint_never_adds_a_folder_the_caller_cannot_read() -> None:
    folders = [FolderInfo(id=HR, name="HR"), FolderInfo(id=HR_ARCHIVE, name="HR Archive")]

    result = resolve("hr", allowed=[HR], folders=folders)

    assert result.folder_ids == [HR]


# ---- no narrowing ------------------------------------------------------------------------------


@pytest.mark.parametrize("hint", ["", "   ", "\n\t"])
def test_an_empty_hint_keeps_the_full_allowed_set_and_sets_no_flag(hint: str) -> None:
    result = resolve(hint, allowed=[HR, FINANCE])

    assert set(result.folder_ids) == {HR, FINANCE}
    assert result.flag is None


def test_a_hint_that_matches_nothing_keeps_the_full_set_and_is_flagged_as_ignored() -> None:
    result = resolve("Marketing", allowed=[HR, FINANCE])

    assert set(result.folder_ids) == {HR, FINANCE}
    assert result.flag == "folder_hint_ignored"


def test_a_hint_naming_a_folder_the_user_cannot_read_changes_nothing() -> None:
    result = resolve("Legal", allowed=[HR, FINANCE])  # Legal exists but is not readable

    assert set(result.folder_ids) == {HR, FINANCE}
    assert LEGAL not in result.folder_ids
    assert result.flag == "folder_hint_ignored"


def test_without_a_folder_list_a_hint_cannot_narrow_anything() -> None:
    result = resolve("Finance", allowed=[HR, FINANCE], folders=[])

    assert set(result.folder_ids) == {HR, FINANCE}
    assert result.flag == "folder_hint_ignored"


@pytest.mark.parametrize("hint", [".*", ".", "[a-z]+", "(", "^F", "Fin.*", "%", "*", "F|L"])
def test_a_hint_is_text_to_find_never_a_pattern(hint: str) -> None:
    result = resolve(hint, allowed=[HR, FINANCE, LEGAL])

    assert set(result.folder_ids) == {HR, FINANCE, LEGAL}
    assert result.flag == "folder_hint_ignored"


def test_a_very_long_hint_is_ignored_not_an_error() -> None:
    result = resolve("Finance " * 500, allowed=[HR, FINANCE])

    assert set(result.folder_ids) <= {HR, FINANCE}
    assert result.flag in {"folder_hint_ignored", "folder_hint_applied"}


def test_no_allowed_folders_means_nothing_to_search_whatever_the_hint() -> None:
    for hint in ("", "Finance", "Marketing", ".*"):
        assert resolve(hint, allowed=[]).folder_ids == []


def test_repeated_allowed_ids_do_not_widen_the_result() -> None:
    result = resolve("Finance", allowed=[FINANCE, FINANCE, HR])

    assert set(result.folder_ids) == {FINANCE}


def test_the_inputs_are_not_changed() -> None:
    allowed = [HR, FINANCE]
    folders = list(FOLDERS)

    resolve("Finance", allowed=allowed, folders=folders)

    assert allowed == [HR, FINANCE]
    assert folders == FOLDERS


# ---- the property: always a subset of what is allowed -------------------------------------------

NAME_WORDS = ["hr", "finance", "legal", "ops", "policy", "archive", "board", "2024", "ünï", "विभाग"]
HOSTILE_HINTS = ["", " ", ".*", "*", "%", "'; DROP TABLE x;--", "\n", "x" * 300, "../..", "all"]


def _random_case(rng: random.Random):  # type: ignore[no-untyped-def]
    infos = [
        FolderInfo(
            id=uuid.UUID(int=rng.getrandbits(128), version=4),
            name=" ".join(rng.sample(NAME_WORDS, rng.randint(1, 3))),
        )
        for _ in range(rng.randint(0, 8))
    ]
    allowed = [rng.choice(infos).id for _ in range(rng.randint(0, 6))] if infos else []
    allowed += [uuid.UUID(int=rng.getrandbits(128), version=4) for _ in range(rng.randint(0, 2))]
    rng.shuffle(allowed)
    names = [info.name for info in infos]
    kinds = [
        lambda: rng.choice(HOSTILE_HINTS),
        lambda: rng.choice(names) if names else "hr",
        lambda: rng.choice(names).upper() if names else "HR",
        lambda: (lambda n: n[rng.randint(0, len(n) // 2) :])(rng.choice(names)) if names else "r",
        lambda: " ".join(rng.sample(NAME_WORDS, rng.randint(1, 3))),
        lambda: rng.choice(NAME_WORDS),
    ]
    return infos, allowed, rng.choice(kinds)()


def test_the_result_is_always_a_subset_of_the_allowed_folders_for_random_inputs() -> None:
    rng = random.Random(20261120)
    for _ in range(600):
        infos, allowed, hint = _random_case(rng)

        result = resolve_folder_hint(hint=hint, folders=infos, allowed_folder_ids=allowed)

        assert set(result.folder_ids) <= set(allowed), (hint, infos, allowed)
        assert len(result.folder_ids) <= len(set(allowed)) or set(result.folder_ids) == set(allowed)
        assert result.flag in {None, "folder_hint_applied", "folder_hint_ignored"}
        if not allowed:
            assert result.folder_ids == []
        if result.flag == "folder_hint_applied":
            names = {info.id: info.name.casefold() for info in infos}
            needle = hint.strip().casefold()
            assert result.folder_ids
            for folder_id in result.folder_ids:
                assert folder_id in names  # only a folder whose name was given can be chosen
                assert needle in names[folder_id] or names[folder_id] in needle
        else:
            assert set(result.folder_ids) == set(allowed)  # nothing narrowed: the full set


def test_a_hint_naming_an_unreadable_folder_never_selects_it_for_random_inputs() -> None:
    rng = random.Random(7)
    for _ in range(300):
        infos, allowed, _hint = _random_case(rng)
        unreadable = [info for info in infos if info.id not in allowed]
        if not unreadable:
            continue
        target = rng.choice(unreadable)

        result = resolve_folder_hint(hint=target.name, folders=infos, allowed_folder_ids=allowed)

        assert not set(result.folder_ids) & {info.id for info in unreadable}
