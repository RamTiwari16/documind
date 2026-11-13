"""The part of the conversation that goes into a turn (spec component 6).

Only the last six messages are used (spec 5.1 step 4), cleaned of invisible characters and shaped
so every provider accepts them: the first message is the user's, roles alternate, and the last one
is the assistant's (the new question follows it). A trailing user message is a turn that never got
an answer; it is dropped rather than merged into the new question.
"""

from collections.abc import Sequence

from app.core.chat_models import HISTORY_WINDOW, HistoryMessage
from app.core.neutralize import strip_invisible


def window(messages: Sequence[HistoryMessage]) -> list[HistoryMessage]:
    cleaned = [
        HistoryMessage(role=message.role, content=strip_invisible(message.content).strip())
        for message in messages[-HISTORY_WINDOW:]
    ]
    merged: list[HistoryMessage] = []
    for message in cleaned:
        if not message.content:
            continue
        if not merged and message.role == "assistant":
            continue
        if merged and merged[-1].role == message.role:
            merged[-1] = HistoryMessage(
                role=message.role, content=f"{merged[-1].content}\n\n{message.content}"
            )
        else:
            merged.append(message)
    while merged and merged[-1].role == "user":
        merged.pop()
    return merged
