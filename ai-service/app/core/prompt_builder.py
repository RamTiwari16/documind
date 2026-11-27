"""Renders the versioned prompt templates (spec components 1 and 7, docs/plan/M3.md decision 5).

Templates live in `app/prompts/` and carry their version in the file name (`system.v2.j2`); the
version string stored with every message is the file stem (`system.v2`). Jinja2 runs with
`StrictUndefined`, so a variable a template needs but the code forgot raises instead of rendering
an empty string. Autoescape is off on purpose: the output is a prompt, not HTML, and escaping would
only add noise for the model. What is untrusted is neutralised *before* it reaches a template
(`neutralize.py`): chunk text, file names, the user's strings and the conversation.

Each request gets its own random canary (rule 4 of the system prompt). If the model ever prints it
the answer is blocked: it can only have come from the system prompt. What this covers is narrow: a
model that repeats the system prompt *with* the canary line. A model that paraphrases the rules, or
repeats them without that line, is not caught by it. The rules are not secret (they are in this
repository); the canary is a tripwire for "the model is dumping its prompt", not a confidentiality
control.
"""

import secrets
from collections.abc import Sequence
from pathlib import Path
from typing import Any, Literal

from jinja2 import Environment, FileSystemLoader, StrictUndefined

from app.core.chat_models import ChatUser, HistoryMessage
from app.core.neutralize import neutralize_text, single_line
from app.core.retrieval import RetrievedChunk
from app.core.text import cap_utf16
from app.core.tools import TOOL_DEFINITIONS

PROMPTS_DIR = Path(__file__).resolve().parents[1] / "prompts"
SYSTEM_TEMPLATE = "system.v2.j2"
QA_TEMPLATE = "qa.v2.j2"
REWRITE_TEMPLATE = "rewrite.v2.j2"
SUMMARIZE_TEMPLATE = "summarize.v1.j2"
INTENT_TEMPLATE = "intent.v1.j2"
HISTORY_SUMMARY_TEMPLATE = "history_summary.v1.j2"
TOOL_CHOICE_TEMPLATE = "tool_choice.v1.j2"
TOOLS_ANSWER_TEMPLATE = "tools_answer.v1.j2"
SYSTEM_TOOLS_TEMPLATE = "system_tools.v1.j2"

LANGUAGE_NAMES = {"en": "English", "hi": "Hindi"}
NO_DEPARTMENT = "no department"

MAX_NAME_CHARS = 80
MAX_MEMORY_CHARS = 200
MAX_FILE_NAME_CHARS = 120
MAX_REWRITE_MESSAGE_CHARS = 600
MAX_SUMMARY_MESSAGE_CHARS = 1_000  # one message as the history summary prompt shows it
MAX_SUMMARY_CHARS = 4_000  # the history summary (the .NET API ignores anything longer)
MAX_INTENT_QUESTION_CHARS = 2_000
MAX_FOLDER_NAME_CHARS = 80  # a folder name in the answer prompt
MAX_INTENT_CONTEXT_CHARS = 300  # one earlier message as the classifier sees it
MAX_TOOL_RESULT_LINE_CHARS = 8_200  # one tool result line (the result itself is capped at 8,000)
MAX_TOOL_QUESTION_CHARS = 2_000

QaMode = Literal["answer", "lookup"]


def new_canary() -> str:
    """A fresh unguessable marker. The `qx-` prefix is rare in prose, so the output filter rarely
    has to hold back a letter that merely looks like the start of it."""
    return f"qx-{secrets.token_hex(8)}"


def template_version(template_name: str) -> str:
    """`system.v1.j2` -> `system.v1`."""
    return Path(template_name).stem


def prepare_summary(summary: str) -> str:
    """A history summary as it goes into a prompt: hidden characters gone, every angle bracket
    defused (it cannot forge or close a tag), at most `MAX_SUMMARY_CHARS`. The summary was written
    by a model from a conversation, so it is untrusted text like a document chunk."""
    return cap_utf16(neutralize_text(summary).strip(), MAX_SUMMARY_CHARS).rstrip()


def memories_as_preferences(memories: Sequence[str]) -> str:
    if not memories:
        return ""
    return "The user asked you to remember: " + "; ".join(memories) + "."


class PromptBuilder:
    def __init__(self, templates_dir: Path = PROMPTS_DIR) -> None:
        self._env = Environment(
            loader=FileSystemLoader(str(templates_dir)),
            undefined=StrictUndefined,
            autoescape=False,  # noqa: S701 (a prompt, not HTML: see the module docstring)
            trim_blocks=True,
            lstrip_blocks=True,
            keep_trailing_newline=False,
        )

    @property
    def system_version(self) -> str:
        return template_version(SYSTEM_TEMPLATE)

    @property
    def tools_answer_version(self) -> str:
        """The version reported (`meta.templateVersion`) for an answer built from tool results."""
        return template_version(TOOLS_ANSWER_TEMPLATE)

    def render(self, template_name: str, **context: Any) -> str:
        """Renders one template; a variable it needs but `context` lacks raises."""
        text = self._env.get_template(template_name).render(**context)
        return "\n".join(line.rstrip() for line in text.split("\n")).strip()

    def render_system(
        self,
        *,
        user: ChatUser,
        memories: Sequence[str],
        canary: str,
        fallback_message: str,
        field_chars: int = MAX_NAME_CHARS,
    ) -> str:
        return self.render(
            SYSTEM_TEMPLATE,
            fallback_message=fallback_message,
            canary=canary,
            user={
                "name": single_line(user.name, field_chars),
                "role": user.role,
                "department": single_line(user.department, field_chars) or NO_DEPARTMENT,
                "language": LANGUAGE_NAMES[user.language],
            },
            memories_as_preferences=memories_as_preferences(
                [single_line(memory, MAX_MEMORY_CHARS) for memory in memories]
            ),
        )

    def render_qa(
        self,
        *,
        chunks: Sequence[RetrievedChunk],
        question: str,
        summary: str = "",
        mode: QaMode = "answer",
        folder: str = "",
    ) -> str:
        """The user message of a document turn: the fenced summary of the older chat (if any), the
        documents, the folder the user named (only when a folder hint narrowed the search), the
        instruction (`answer`, or `lookup` for "which file has ...") and the question. `folder`
        comes from the readable folder list, never from the user's text; it is cleaned here."""
        return self.render(
            QA_TEMPLATE,
            chunks=_chunks_for_template(chunks),
            question=neutralize_text(question).strip(),
            summary=prepare_summary(summary),
            mode=mode,
            folder=single_line(folder, MAX_FOLDER_NAME_CHARS).replace('"', "'"),
        )

    def render_system_tools(
        self,
        *,
        user: ChatUser,
        memories: Sequence[str],
        canary: str,
        field_chars: int = MAX_NAME_CHARS,
    ) -> str:
        """The system prompt of an answer built from tool results (rules, the user line, the
        canary)."""
        return self.render(
            SYSTEM_TOOLS_TEMPLATE,
            canary=canary,
            user={
                "name": single_line(user.name, field_chars),
                "role": user.role,
                "department": single_line(user.department, field_chars) or NO_DEPARTMENT,
                "language": LANGUAGE_NAMES[user.language],
            },
            memories_as_preferences=memories_as_preferences(
                [single_line(memory, MAX_MEMORY_CHARS) for memory in memories]
            ),
        )

    def render_tool_choice(
        self,
        *,
        question: str,
        tools: Sequence[str],
        results: Sequence[str],
        recent: Sequence[HistoryMessage] = (),
    ) -> str:
        """The prompt of one tool choice. `tools` are the OFFERED names (the only ones the prompt
        mentions); their descriptions are fixed text. `results` are the lines of the tool calls so
        far (already cleaned by `core/tools`; cleaned again here, so no line can close the
        fence)."""
        return self.render(
            TOOL_CHOICE_TEMPLATE,
            tools=[TOOL_DEFINITIONS[name] for name in tools],
            results=_result_lines(results),
            recent=[
                {
                    "label": "User" if message.role == "user" else "Assistant",
                    "content": single_line(message.content, MAX_INTENT_CONTEXT_CHARS),
                }
                for message in recent
            ],
            question=neutralize_text(question).strip()[:MAX_TOOL_QUESTION_CHARS],
        )

    def render_tools_answer(self, *, question: str, results: Sequence[str]) -> str:
        """The user message of an answer built from tool results: the fenced results, then the
        question."""
        return self.render(
            TOOLS_ANSWER_TEMPLATE,
            results=_result_lines(results),
            question=neutralize_text(question).strip()[:MAX_TOOL_QUESTION_CHARS],
        )

    def render_summarize(
        self, *, chunks: Sequence[RetrievedChunk], question: str, partial: bool = False
    ) -> str:
        """`partial`: the chunks are only the first part of a longer document (the
        `summarize_document` tool path), and the summary must say so."""
        return self.render(
            SUMMARIZE_TEMPLATE,
            chunks=_chunks_for_template(chunks),
            question=neutralize_text(question).strip(),
            partial=partial,
        )

    def render_intent(self, *, question: str, recent: Sequence[HistoryMessage] = ()) -> str:
        """The classifier prompt: the question, and (as fenced context) the last messages of the
        chat, each cut to `MAX_INTENT_CONTEXT_CHARS`, on one line, with tags defused."""
        return self.render(
            INTENT_TEMPLATE,
            question=neutralize_text(question).strip()[:MAX_INTENT_QUESTION_CHARS],
            recent=[
                {
                    "label": "User" if message.role == "user" else "Assistant",
                    "content": single_line(message.content, MAX_INTENT_CONTEXT_CHARS),
                }
                for message in recent
            ],
        )

    def render_history_summary(
        self, *, previous: str | None, messages: Sequence[HistoryMessage]
    ) -> str:
        return self.render(
            HISTORY_SUMMARY_TEMPLATE,
            previous=prepare_summary(previous or ""),
            messages=[
                {
                    "label": "User" if message.role == "user" else "Assistant",
                    "content": single_line(message.content, MAX_SUMMARY_MESSAGE_CHARS),
                }
                for message in messages
            ],
        )

    def render_rewrite(self, *, history: Sequence[HistoryMessage], question: str) -> str:
        return self.render(
            REWRITE_TEMPLATE,
            history=[
                {
                    "label": "User" if message.role == "user" else "Assistant",
                    "content": single_line(message.content, MAX_REWRITE_MESSAGE_CHARS),
                }
                for message in history
            ],
            question=neutralize_text(question).strip(),
        )


def _result_lines(results: Sequence[str]) -> list[str]:
    """Each tool result line as one clean line with every angle bracket defused."""
    return [single_line(line, MAX_TOOL_RESULT_LINE_CHARS) for line in results]


def _chunks_for_template(chunks: Sequence[RetrievedChunk]) -> list[dict[str, Any]]:
    return [
        {
            "n": chunk.n,
            "file_name": single_line(chunk.file_name, MAX_FILE_NAME_CHARS).replace('"', "'"),
            "page": chunk.page,
            "text": neutralize_text(chunk.text).strip(),
        }
        for chunk in chunks
    ]
