"""The e5 adapter, against a stand-in for `sentence_transformers` (an optional extra)."""

import sys
import threading
import types
from typing import Any, ClassVar

import pytest

from app.adapters.embeddings.fake import FakeEmbedder
from app.adapters.embeddings.local_e5 import LocalE5Embedder


class _Vector(list[float]):
    """Looks enough like a numpy row for `.tolist()`."""

    def tolist(self) -> list[float]:
        return list(self)


class _FakeModel:
    instances: ClassVar[list["_FakeModel"]] = []

    def __init__(self, name: str, device: str = "cpu", **kwargs: Any) -> None:
        self.name = name
        self.device = device
        self.encode_calls: list[dict[str, Any]] = []
        self.encode_threads: list[int] = []
        _FakeModel.instances.append(self)

    def get_sentence_embedding_dimension(self) -> int:
        return 3

    def encode(self, texts: list[str], **kwargs: Any) -> list[_Vector]:
        self.encode_threads.append(threading.get_ident())
        self.encode_calls.append({"texts": list(texts), **kwargs})
        return [_Vector([float(len(text)), 0.0, 1.0]) for text in texts]


@pytest.fixture
def fake_library(monkeypatch: pytest.MonkeyPatch) -> type[_FakeModel]:
    _FakeModel.instances = []
    module = types.ModuleType("sentence_transformers")
    module.SentenceTransformer = _FakeModel  # type: ignore[attr-defined]
    monkeypatch.setitem(sys.modules, "sentence_transformers", module)
    return _FakeModel


async def test_passages_get_the_e5_prefix_and_come_back_as_plain_lists(
    fake_library: type[_FakeModel],
) -> None:
    embedder = LocalE5Embedder("intfloat/multilingual-e5-small", batch_size=16)

    vectors = await embedder.embed_passages(["leave policy", "travel"])

    [model] = fake_library.instances
    [call] = model.encode_calls
    assert call["texts"] == ["passage: leave policy", "passage: travel"]
    assert call["normalize_embeddings"] is True
    assert call["batch_size"] == 16
    assert call["show_progress_bar"] is False
    assert vectors == [
        [len("passage: leave policy") * 1.0, 0.0, 1.0],
        [len("passage: travel") * 1.0, 0.0, 1.0],
    ]
    assert type(vectors[0]) is list


async def test_the_model_is_loaded_once_and_with_the_configured_name_and_device(
    fake_library: type[_FakeModel],
) -> None:
    embedder = LocalE5Embedder("intfloat/multilingual-e5-small", device="cpu")

    await embedder.embed_passages(["a"])
    await embedder.embed_passages(["b"])

    assert len(fake_library.instances) == 1
    assert fake_library.instances[0].name == "intfloat/multilingual-e5-small"
    assert fake_library.instances[0].device == "cpu"


async def test_the_encoder_runs_off_the_event_loop_thread(fake_library: type[_FakeModel]) -> None:
    embedder = LocalE5Embedder("m")

    await embedder.embed_passages(["a"])

    assert fake_library.instances[0].encode_threads[0] != threading.get_ident()


async def test_nothing_is_loaded_for_an_empty_batch(fake_library: type[_FakeModel]) -> None:
    embedder = LocalE5Embedder("m")

    assert await embedder.embed_passages([]) == []
    assert fake_library.instances == []


def test_the_dimension_and_name_come_from_the_model(fake_library: type[_FakeModel]) -> None:
    embedder = LocalE5Embedder("intfloat/multilingual-e5-small")

    assert embedder.dimension == 3
    assert embedder.model_name == "intfloat/multilingual-e5-small"


def test_a_missing_library_says_which_extra_to_install(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setitem(
        sys.modules, "sentence_transformers", None
    )  # makes `import` raise ImportError
    embedder = LocalE5Embedder("m")

    with pytest.raises(RuntimeError, match="embeddings"):
        _ = embedder.dimension


async def test_queries_get_the_e5_query_prefix_not_the_passage_prefix(
    fake_library: type[_FakeModel],
) -> None:
    embedder = LocalE5Embedder("intfloat/multilingual-e5-small", batch_size=8)

    vectors = await embedder.embed_queries(["what is the leave policy?"])

    [model] = fake_library.instances
    [call] = model.encode_calls
    assert call["texts"] == ["query: what is the leave policy?"]
    assert call["normalize_embeddings"] is True
    assert vectors == [[len("query: what is the leave policy?") * 1.0, 0.0, 1.0]]


async def test_queries_and_passages_share_one_loaded_model(fake_library: type[_FakeModel]) -> None:
    embedder = LocalE5Embedder("m")

    await embedder.embed_passages(["a"])
    await embedder.embed_queries(["b"])

    assert len(fake_library.instances) == 1
    assert [c["texts"] for c in fake_library.instances[0].encode_calls] == [
        ["passage: a"],
        ["query: b"],
    ]


async def test_nothing_is_loaded_for_an_empty_query_batch(fake_library: type[_FakeModel]) -> None:
    assert await LocalE5Embedder("m").embed_queries([]) == []
    assert fake_library.instances == []


async def test_the_fake_embedder_gives_a_query_the_vector_of_the_same_passage_text() -> None:
    embedder = FakeEmbedder(dimension=6)

    [passage] = await embedder.embed_passages(["leave policy"])
    [query] = await embedder.embed_queries(["leave policy"])

    assert query == passage
    assert embedder.query_calls == [["leave policy"]]
    assert embedder.calls == [["leave policy"]]
