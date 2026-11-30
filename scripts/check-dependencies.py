"""Checks docs/dependencies.md against the manifests and lock files (spec 2.1, review checklist "Licences").

    python scripts/check-dependencies.py

* every direct NuGet package (`backend/Directory.Packages.props`), every direct npm package
  (`frontend/package.json`) and every direct Python package (`ai-service/pyproject.toml`: the main list,
  the extras, the dev group) has a row in the document;
* when a row carries a version, it matches the manifest's (npm ranges are compared without `^` or `~`);
* every package of `ai-service/uv.lock` has a row (the document lists the whole Python lock);
* no banned library appears in any lock file or manifest: MediatR 13+, AutoMapper 15+, FluentAssertions 8+,
  MassTransit 9+ (versioned bans), PyMuPDF, LangChain, LlamaIndex (never);
* `ai-service/eval/requirements-deepeval.txt` (installed with `--require-hashes`, outside the lock; ADR-021)
  pins every package with `==` and at least one sha256 hash, names no index, URL or editable install,
  and holds no banned library.

Standard library only. Exit code 0 = consistent, 1 = something is missing or banned.
"""

import json
import re
import sys
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DOC = ROOT / "docs" / "dependencies.md"
DEEPEVAL_FILE = ROOT / "ai-service" / "eval" / "requirements-deepeval.txt"

VERSIONED_BANS = {"mediatr": 13, "automapper": 15, "fluentassertions": 8, "masstransit": 9}
NEVER = ("pymupdf", "langchain", "llama-index", "llama_index", "llamaindex")


def normalise(name: str) -> str:
    return re.sub(r"[-_.]+", "-", name).lower()


def doc_rows(text: str, scopes: set[str]) -> dict[str, list[str]]:
    """Package name -> versions found in the first two cells of every table row (name, version).
    A row named `@scope/*` is recorded in `scopes` and covers every package of that scope."""
    rows: dict[str, list[str]] = {}
    for line in text.splitlines():
        if not line.startswith("|") or set(line) <= {"|", "-", " "}:
            continue
        cells = [cell.strip().strip("`") for cell in line.strip().strip("|").split("|")]
        if len(cells) < 2:
            continue
        cell = re.sub(r"\s*\([^)]*\)", "", cells[0])  # "uvloop (Linux only)" -> "uvloop"
        for name in re.split(r"\s*(?:,| and | / )\s*", cell):
            name = name.strip().strip("`")
            if name:
                rows.setdefault(normalise(name), []).append(cells[1])
                if name.endswith("/*"):  # "@angular/* (common, core, ...)" covers the whole scope
                    scopes.add(normalise(name[:-1]))
    return rows


def major(version: str) -> int | None:
    found = re.match(r"[^\d]*(\d+)", version)
    return int(found.group(1)) if found else None


def nuget_packages() -> dict[str, str]:
    text = (ROOT / "backend" / "Directory.Packages.props").read_text(encoding="utf-8")
    return dict(re.findall(r'<PackageVersion Include="([^"]+)" Version="([^"]+)"', text))


def npm_packages() -> dict[str, str]:
    data = json.loads((ROOT / "frontend" / "package.json").read_text(encoding="utf-8"))
    found: dict[str, str] = {}
    for section in ("dependencies", "devDependencies"):
        found.update(data.get(section, {}))
    return found


def python_direct() -> list[str]:
    data = tomllib.loads((ROOT / "ai-service" / "pyproject.toml").read_text(encoding="utf-8"))
    requirements: list[str] = list(data["project"]["dependencies"])
    for extra in data["project"].get("optional-dependencies", {}).values():
        requirements += extra
    for group in data.get("dependency-groups", {}).values():
        requirements += [item for item in group if isinstance(item, str)]
    return [re.split(r"[\s<>=!~\[;]", requirement, maxsplit=1)[0] for requirement in requirements]


def python_locked() -> dict[str, str]:
    data = tomllib.loads((ROOT / "ai-service" / "uv.lock").read_text(encoding="utf-8"))
    return {
        package["name"]: package.get("version", "")
        for package in data["package"]
        if package["name"] != "documind-ai-service"
    }


def npm_locked() -> list[str]:
    lock = ROOT / "frontend" / "package-lock.json"
    if not lock.exists():
        return []
    data = json.loads(lock.read_text(encoding="utf-8"))
    return [key.rsplit("node_modules/", 1)[-1] for key in data.get("packages", {}) if key]


def deepeval_requirements(path: Path | None = None) -> tuple[list[str], list[tuple[str, str]]]:
    """(problems with the hash-pinned file, [(name, version)]) of `eval/requirements-deepeval.txt`."""
    path = path or DEEPEVAL_FILE
    if not path.exists():
        return ["the DeepEval requirements file is missing"], []
    problems: list[str] = []
    packages: list[tuple[str, str]] = []
    hashes: dict[str, int] = {}
    current = ""
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip().rstrip("\\").strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("--hash=sha256:"):
            if re.fullmatch(r"--hash=sha256:[0-9a-f]{64}", line) and current:
                hashes[current] += 1
            else:
                problems.append(
                    f"deepeval requirements: a malformed hash line after {current or '?'}"
                )
            continue
        match = re.fullmatch(r"([A-Za-z0-9][A-Za-z0-9._-]*)==([A-Za-z0-9.!+_-]+)", line)
        if match is None:
            problems.append(f"deepeval requirements: {line[:60]!r} is not a pinned name==version")
            continue
        current = match.group(1)
        packages.append((current, match.group(2)))
        hashes[current] = 0
    problems += [
        f"deepeval requirements: {name} has no hash" for name, count in hashes.items() if count == 0
    ]
    return problems, packages


def banned(name: str, version: str) -> str | None:
    lowered = normalise(name)
    if any(lowered.startswith(normalise(item)) for item in NEVER):
        return f"{name} is banned"
    limit = VERSIONED_BANS.get(lowered)
    if limit is not None and (major(version) or 0) >= limit:
        return f"{name} {version} is banned (v{limit}+)"
    return None


def main() -> int:
    scopes: set[str] = set()
    rows = doc_rows(DOC.read_text(encoding="utf-8"), scopes)
    problems: list[str] = []

    def need(kind: str, name: str, version: str | None, *, compare: bool = True) -> None:
        listed = rows.get(normalise(name))
        if listed is None and any(normalise(name).startswith(scope) for scope in scopes):
            listed = [version or ""]
            compare = False
        if listed is None:
            problems.append(f"{kind}: {name} has no row in docs/dependencies.md")
            return
        if not (compare and version):
            return
        wanted = version.lstrip("^~")
        cells = [cell for cell in listed if re.search(r"\d", cell)]  # "-" means "not recorded"
        if not cells:
            return
        if kind == "npm":  # the manifest holds a range, the document the installed version
            agree = any(
                str(major(wanted)) == str(major(part))
                for cell in cells
                for part in cell.split(" / ")
            )
        else:
            agree = any(wanted == cell.lstrip("^~") or wanted in cell for cell in cells)
        if not agree:
            problems.append(
                f"{kind}: {name} is {version} in the manifest, the document says {cells}"
            )

    nuget = nuget_packages()
    for name, version in nuget.items():
        need("nuget", name, version)
        if (reason := banned(name, version)) is not None:
            problems.append(f"nuget: {reason}")
    npm = npm_packages()
    for name, version in npm.items():
        need("npm", name, version)
        if (reason := banned(name, version.lstrip("^~"))) is not None:
            problems.append(f"npm: {reason}")
    for name in python_direct():
        need("python (direct)", name, None, compare=False)
    locked = python_locked()
    for name, version in locked.items():
        need("python (uv.lock)", name, version)
        if (reason := banned(name, version)) is not None:
            problems.append(f"python: {reason}")
    for name in npm_locked():
        if (reason := banned(name, "0")) is not None:
            problems.append(f"npm lock: {reason}")
    file_problems, evaluation = deepeval_requirements()
    problems += file_problems
    for name, version in evaluation:
        if (reason := banned(name, version)) is not None:
            problems.append(f"deepeval requirements: {reason}")

    for problem in sorted(set(problems)):
        print(problem)
    print(
        f"checked {len(nuget)} NuGet, {len(npm)} npm, {len(locked)} Python lock entries and "
        f"{len(evaluation)} hash-pinned DeepEval packages: "
        + ("OK" if not problems else f"{len(set(problems))} problem(s)")
    )
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
