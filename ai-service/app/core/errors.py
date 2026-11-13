"""Ingestion failures, classified so the worker knows whether retrying can help.

`code` is a stable identifier the API stores and shows to people who may see it; `message` is a
fixed sentence per code. Neither ever contains text from the document or from an exception.
"""

MESSAGES: dict[str, str] = {
    "File.NotFound": "The stored file could not be found.",
    "File.PathRejected": "The stored file path was rejected.",
    "File.TooLarge": "The file is larger than the worker accepts.",
    "File.HashMismatch": "The stored file does not match the uploaded file.",
    "Pdf.Encrypted": "The PDF is password protected.",
    "Pdf.Unreadable": "The PDF could not be read.",
    "Pdf.TooManyPages": "The PDF has more pages than the worker accepts.",
    "Pdf.TooMuchText": "The PDF contains more text than the worker accepts.",
    "Pdf.TooComplex": "The PDF took too long or too much memory to read.",
    "Pdf.NoText": "The PDF contains no extractable text (a scan without text is not supported).",
    "Embedding.Failed": "The text could not be embedded.",
    "VectorStore.Unavailable": "The search index could not be updated.",
    "VectorStore.DimensionMismatch": "The search index was built with a different embedding model.",
    "Messaging.PublishFailed": "The result could not be reported.",
    "Unexpected": "An unexpected error stopped the ingestion.",
}


def message_for(code: str) -> str:
    return MESSAGES.get(code, MESSAGES["Unexpected"])


class IngestionError(Exception):
    """Base class. `permanent` means that running the same message again cannot succeed."""

    permanent: bool

    def __init__(self, code: str, *, permanent: bool) -> None:
        super().__init__(code)
        self.code = code
        self.permanent = permanent


class PermanentIngestionError(IngestionError):
    def __init__(self, code: str) -> None:
        super().__init__(code, permanent=True)


class TransientIngestionError(IngestionError):
    def __init__(self, code: str) -> None:
        super().__init__(code, permanent=False)
