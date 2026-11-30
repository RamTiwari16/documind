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


# ---- M3: the new core modules, the LLM adapters and the confinement of third-party SDKs ---------

CHAT_CORE_MODULES = (
    "chat_models",
    "citations",
    "context_budget",
    "fallback",
    "guardrails",
    "history",
    "neutralize",
    "output_filter",
    "prompt_builder",
    "retrieval",
    "rewrite",
)
LLM_ADAPTERS = ("base", "fake", "gemini", "ollama", "resilient")


def _top_level_modules(file: Path) -> set[str]:
    modules: set[str] = set()
    for node in ast.walk(ast.parse(file.read_text(encoding="utf-8"))):
        if isinstance(node, ast.Import):
            modules.update(alias.name.split(".")[0] for alias in node.names)
        elif isinstance(node, ast.ImportFrom) and node.level == 0 and node.module:
            modules.add(node.module.split(".")[0])
    return modules


def _files_importing(module: str) -> set[str]:
    return {
        file.relative_to(APP_ROOT).as_posix()
        for file in APP_ROOT.rglob("*.py")
        if module in _top_level_modules(file)
    }


def test_the_chat_modules_exist_and_sit_inside_the_protected_packages() -> None:
    for name in CHAT_CORE_MODULES:
        assert (APP_ROOT / "core" / f"{name}.py").is_file(), name
    assert (APP_ROOT / "services" / "chat_orchestrator.py").is_file()
    for name in LLM_ADAPTERS:
        assert (APP_ROOT / "adapters" / "llm" / f"{name}.py").is_file(), name


def test_core_and_services_import_only_the_llm_protocol_not_a_provider() -> None:
    protected_files = [
        *(APP_ROOT / "core").rglob("*.py"),
        *(APP_ROOT / "services").rglob("*.py"),
    ]
    imported_llm_modules = {
        ".".join(path[:4])
        for file in protected_files
        for path in _imported_paths(file, APP_ROOT)
        if tuple(path[:3]) == ("app", "adapters", "llm")
    }

    assert imported_llm_modules == {"app.adapters.llm.base"}


def test_the_gemini_sdk_is_imported_by_one_file_only() -> None:
    assert _files_importing("google") == {"adapters/llm/gemini.py"}


def test_httpx_is_imported_by_the_ollama_adapter_and_the_tool_executor_only() -> None:
    # M6 added the HTTP adapter that calls .NET for tools (docs/plan/M6.md).
    assert _files_importing("httpx") == {
        "adapters/llm/ollama.py",
        "adapters/tools/http_executor.py",
    }


def test_jinja_is_imported_by_the_prompt_builder_only() -> None:
    assert _files_importing("jinja2") == {"core/prompt_builder.py"}


def test_qdrant_is_imported_by_the_store_and_the_worker_only() -> None:
    # The worker names the client's type; both composition roots build it through
    # `create_qdrant_client` in the store module, so the proxy rule lives in one place.
    assert _files_importing("qdrant_client") == {
        "adapters/vectorstore/qdrant_store.py",
        "worker.py",
    }


def test_the_llm_adapters_never_import_services_or_the_api() -> None:
    for file in (APP_ROOT / "adapters" / "llm").rglob("*.py"):
        for path in _imported_paths(file, APP_ROOT):
            assert tuple(path[:2]) not in {("app", "services"), ("app", "api")}, (
                f"{file.relative_to(APP_ROOT)} imports {'.'.join(path)}"
            )


def _import_closure(entry: str) -> set[str]:
    """Every `app` module a module pulls in, directly or not (as dotted names)."""
    seen: set[str] = set()
    pending = [entry]
    while pending:
        name = pending.pop()
        if name in seen:
            continue
        seen.add(name)
        base = APP_ROOT.joinpath(*name.split(".")[1:])
        file = (
            base.with_suffix(".py") if base.with_suffix(".py").is_file() else base / "__init__.py"
        )
        if not file.is_file():
            continue
        for path in _imported_paths(file, APP_ROOT):
            for length in range(len(path), 1, -1):
                candidate = ".".join(path[:length])
                if (APP_ROOT.joinpath(*path[1:length]).with_suffix(".py")).is_file():
                    pending.append(candidate)
                    break
    return seen


def test_the_ingestion_worker_cannot_reach_the_chat_or_the_gemini_code() -> None:
    # The worker parses untrusted PDFs: it must not be able to import the code that holds the
    # Gemini key or the internal API key, so a compromised parser has nothing to call.
    # (the same walk finds the Gemini adapter from the chat side, so it is not looking at nothing)
    assert "app.adapters.llm.gemini" in _import_closure("app.main")
    closure = _import_closure("app.worker")

    assert "app.services.ingestion_service" in closure
    forbidden = {
        "app.main",
        "app.chat_composition",
        "app.adapters.llm.gemini",
        "app.adapters.llm.ollama",
        "app.services.chat_orchestrator",
    }
    assert not closure & forbidden
    assert not any(name.startswith("app.api") for name in closure)


# ---- M5: PII protection behind `adapters/pii/base.py` (ADR-018) --------------------------------

PII_DETECTOR_FILE = "adapters/pii/presidio_detector.py"
PII_LIBRARIES = ("presidio_analyzer", "presidio_anonymizer", "spacy", "phonenumbers", "tldextract")


def _protected_files() -> list[Path]:
    return [*(APP_ROOT / "core").rglob("*.py"), *(APP_ROOT / "services").rglob("*.py")]


def _files_importing_the_detector() -> set[str]:
    return {
        file.relative_to(APP_ROOT).as_posix()
        for file in APP_ROOT.rglob("*.py")
        if any(
            path[:4] == ["app", "adapters", "pii", "presidio_detector"]
            for path in _imported_paths(file, APP_ROOT)
        )
    }


@pytest.mark.parametrize(
    "source",
    [
        "from app.adapters.pii.presidio_detector import PresidioDetector",
        "from app.adapters.pii import presidio_detector",
        "import app.adapters.pii.presidio_detector",
        "from ..adapters.pii.presidio_detector import PresidioDetector",
    ],
)
def test_rule_flags_the_concrete_pii_adapter(fake_app: Path, source: str) -> None:
    (fake_app / "core" / "bad.py").write_text(source + "\n")

    assert find_forbidden_imports(fake_app, PROTECTED_PACKAGES) != []


@pytest.mark.parametrize(
    "source",
    [
        "from app.adapters.pii.base import PiiDetector, PiiSpan",
        "from app.adapters.pii import base",
        "from ..adapters.pii.base import PiiSpan",
    ],
)
def test_rule_allows_the_pii_protocol(fake_app: Path, source: str) -> None:
    (fake_app / "services" / "ok.py").write_text(source + "\n")

    assert find_forbidden_imports(fake_app, PROTECTED_PACKAGES) == []


def test_the_pii_modules_exist() -> None:
    for name in ("__init__", "base", "presidio_detector"):
        assert (APP_ROOT / "adapters" / "pii" / f"{name}.py").is_file(), name
    for name in ("pii", "structured"):
        assert (APP_ROOT / "core" / f"{name}.py").is_file(), name


def test_core_and_services_import_only_the_pii_protocol_never_the_detector() -> None:
    imported = {
        ".".join(path[:4])
        for file in _protected_files()
        for path in _imported_paths(file, APP_ROOT)
        if tuple(path[:3]) == ("app", "adapters", "pii")
    }

    assert imported == {"app.adapters.pii.base"}  # `core/pii.py` uses PiiSpan and PiiDetector


@pytest.mark.parametrize("library", PII_LIBRARIES)
def test_core_and_services_import_no_pii_library(library: str) -> None:
    importers = {
        name for name in _files_importing(library) if name.startswith(("core/", "services/"))
    }

    assert importers == set(), f"{library} is imported by {sorted(importers)}"


def test_the_pii_libraries_are_imported_by_the_detector_adapter_only() -> None:
    assert _files_importing("presidio_analyzer") == {PII_DETECTOR_FILE}
    for library in PII_LIBRARIES:
        assert _files_importing(library) <= {PII_DETECTOR_FILE}, library


def test_the_pii_protocol_and_its_package_load_without_the_detector_or_its_libraries() -> None:
    # `core/pii.py` imports `adapters/pii/base.py`, which runs `adapters/pii/__init__.py`: neither
    # may pull in spaCy and Presidio (a slow import) just because core wants a type.
    for name in ("base", "__init__"):
        file = APP_ROOT / "adapters" / "pii" / f"{name}.py"
        assert file.is_file(), name
        assert not _top_level_modules(file) & set(PII_LIBRARIES), name
        assert not any("presidio_detector" in path for path in _imported_paths(file, APP_ROOT)), (
            name
        )


def test_only_the_composition_root_builds_the_presidio_detector() -> None:
    assert _files_importing_the_detector() == {"chat_composition.py"}
