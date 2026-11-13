"""Small text clean-ups shared by the extraction adapters and the sandbox's parent."""

import re

_LONE_SURROGATE = re.compile("[\ud800-\udfff]")


def scrub_surrogates(text: str) -> str:
    """Replaces lone UTF-16 surrogates with U+FFFD.

    pypdf decodes broken font maps with `surrogatepass`, so a page can contain a lone surrogate
    (for example U+D800 from a faulty ToUnicode map). Python keeps it, but nothing downstream can
    encode it: UTF-8 refuses it, so JSON written as UTF-8, Qdrant and the embedder would all fail on
    it. A valid pair never reaches here as two separate characters, so only real strays are changed.
    """
    return _LONE_SURROGATE.sub("�", text)
