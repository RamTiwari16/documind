"""Ports and adapters: `core/` and `services/` may only import adapter *protocols* (`base.py`)."""

import ast
from pathlib import Path

import pytest

APP_ROOT = Path(__file__).resolve().parents[2] / "app"
PROTECTED_PACKAGES = ("core", "services")
ADAPTERS_PREFIX = ("app", "adapters")


def _module_name(file: Path, app_root: Path) -> list[str]:
    parts = ["app", *file.relative_to(app_root).with_suffix("").parts]
    return parts[:-1] if parts[-1] == "__init__" else parts


def _imported_paths(file: Path, app_root: Path) -> list[list[str]]:
    package = _module_name(file, app_root)
    if file.name != "__init__.py":
        package = package[:-1]
    paths: list[list[str]] = []
    for node in ast.walk(ast.parse(file.read_text(encoding="utf-8"))):
        if isinstance(node, ast.Import):
            paths.extend(alias.name.split(".") for alias in node.names)
        elif isinstance(node, ast.ImportFrom):
            if node.level:
                base = package[: len(package) - (node.level - 1)]
                module = [*base, *(node.module.split(".") if node.module else [])]
            else:
                module = node.module.split(".") if node.module else []
            paths.extend([*module, alias.name] for alias in node.names)
    return paths


def find_forbidden_imports(app_root: Path, packages: tuple[str, ...]) -> list[str]:
    violations: list[str] = []
    for package in packages:
        for file in sorted((app_root / package).rglob("*.py")):
            for path in _imported_paths(file, app_root):
                if tuple(path[:2]) != ADAPTERS_PREFIX:
                    continue
                if len(path) < 4 or path[3] != "base":
                    violations.append(f"{file.relative_to(app_root)} imports {'.'.join(path)}")
    return violations


def test_core_and_services_do_not_import_concrete_adapters() -> None:
    assert find_forbidden_imports(APP_ROOT, PROTECTED_PACKAGES) == []


def test_protected_packages_exist() -> None:
    for package in PROTECTED_PACKAGES:
        assert (APP_ROOT / package / "__init__.py").is_file()


@pytest.fixture
def fake_app(tmp_path: Path) -> Path:
    for package in ("core", "services", "adapters/llm"):
        (tmp_path / package).mkdir(parents=True)
        (tmp_path / package / "__init__.py").write_text("")
    return tmp_path


@pytest.mark.parametrize(
    "source",
    [
        "from app.adapters.llm.gemini import GeminiClient",
        "from app.adapters.llm import gemini",
        "import app.adapters.llm.gemini",
        "from app.adapters import llm",
        "from ..adapters.llm import gemini",
        "from ..adapters.llm.gemini import GeminiClient",
    ],
)
def test_rule_flags_concrete_adapter_imports(fake_app: Path, source: str) -> None:
    (fake_app / "core" / "bad.py").write_text(source + "\n")

    assert find_forbidden_imports(fake_app, PROTECTED_PACKAGES) != []


@pytest.mark.parametrize(
    "source",
    [
        "from app.adapters.llm.base import LlmClient",
        "from app.adapters.llm import base",
        "from ..adapters.llm.base import LlmClient",
        "from app.config import Settings",
        "import json",
    ],
)
def test_rule_allows_protocol_and_unrelated_imports(fake_app: Path, source: str) -> None:
    (fake_app / "services" / "ok.py").write_text(source + "\n")

    assert find_forbidden_imports(fake_app, PROTECTED_PACKAGES) == []
