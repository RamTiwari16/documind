"""Checks the release documents: every relative Markdown link points at a file or folder that exists.

    python scripts/check-docs.py

Looks at README.md, PROGRESS.md, CLAUDE.md and every Markdown file under docs/. External links
(http, https, mailto) and pure anchors (#...) are not followed. A link into a file may carry an anchor
or a line fragment (`file.cs#L10`): only the path is checked. Mermaid blocks are checked to be closed.
Standard library only. Exit code 0 = all links resolve, 1 = a link is broken.
"""

import re
import sys
from pathlib import Path
from urllib.parse import unquote

ROOT = Path(__file__).resolve().parents[1]
LINK = re.compile(r"(?<!\!)\[[^\]]*\]\(([^)\s]+)(?:\s+\"[^\"]*\")?\)")
IMAGE = re.compile(r"\!\[[^\]]*\]\(([^)\s]+)\)")
SKIP_PREFIXES = ("http://", "https://", "mailto:", "#")


def documents() -> list[Path]:
    found = [ROOT / "README.md", ROOT / "PROGRESS.md", ROOT / "CLAUDE.md"]
    found += sorted((ROOT / "docs").rglob("*.md"))
    return [path for path in found if path.exists()]


def strip_code(text: str) -> str:
    """Links inside code fences and inline code are examples, not links."""
    text = re.sub(r"```.*?```", "", text, flags=re.DOTALL)
    return re.sub(r"`[^`\n]*`", "", text)


def broken_links(path: Path) -> list[str]:
    text = strip_code(path.read_text(encoding="utf-8"))
    problems: list[str] = []
    for target in [*LINK.findall(text), *IMAGE.findall(text)]:
        if target.startswith(SKIP_PREFIXES):
            continue
        relative = unquote(target.split("#", 1)[0].split("?", 1)[0])
        if not relative:
            continue
        resolved = (path.parent / relative).resolve()
        if not resolved.exists():
            problems.append(f"{path.relative_to(ROOT)}: broken link {target}")
    return problems


def unclosed_mermaid(path: Path) -> list[str]:
    text = path.read_text(encoding="utf-8")
    opened = len(re.findall(r"^```mermaid\s*$", text, flags=re.MULTILINE))
    fences = len(re.findall(r"^```", text, flags=re.MULTILINE))
    if fences % 2:
        return [f"{path.relative_to(ROOT)}: an unclosed code fence ({opened} mermaid block(s))"]
    return []


def main() -> int:
    problems: list[str] = []
    for path in documents():
        problems += broken_links(path)
        problems += unclosed_mermaid(path)
    for problem in problems:
        print(problem)
    print(f"checked {len(documents())} documents: " + ("OK" if not problems else f"{len(problems)} problem(s)"))
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
