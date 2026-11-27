"""Ports and adapters for the M5 modules (P12): `core/` and `services/` import no concrete adapter.

The generic rule in `test_import_rules.py` already walks every file of `core/` and `services/`, so
the new modules are covered by it; these tests add what is specific to M5: the modules exist where
they should, nothing in `core/` reaches up into `services/` or the API, and the orchestrator
imports only the protocol (`base.py`) of each adapter it uses, the PII detector included.
"""

from app.adapters.pii import base as _pii_port  # noqa: F401  (the port must exist for the rules)
from tests.unit.test_import_rules import (
    APP_ROOT,
    PROTECTED_PACKAGES,
    _imported_paths,
    find_forbidden_imports,
)

M5_CORE_MODULES = ("intent", "memory_rules", "summary", "direct_replies")


def test_the_m5_core_modules_exist_inside_the_protected_package() -> None:
    for name in M5_CORE_MODULES:
        assert (APP_ROOT / "core" / f"{name}.py").is_file(), name


def test_the_new_core_modules_import_no_concrete_adapter() -> None:
    violations = find_forbidden_imports(APP_ROOT, PROTECTED_PACKAGES)

    assert violations == []


def test_core_never_imports_services_the_api_or_a_composition_root() -> None:
    forbidden_prefixes = {("app", "services"), ("app", "api")}
    forbidden_modules = {("app", "chat_composition"), ("app", "main"), ("app", "worker")}
    for file in (APP_ROOT / "core").rglob("*.py"):
        for path in _imported_paths(file, APP_ROOT):
            assert tuple(path[:2]) not in forbidden_prefixes | forbidden_modules, (
                f"{file.relative_to(APP_ROOT)} imports {'.'.join(path)}"
            )


def test_the_orchestrator_imports_only_the_protocol_of_each_adapter() -> None:
    orchestrator = APP_ROOT / "services" / "chat_orchestrator.py"

    adapter_imports = {
        ".".join(path[:4])
        for path in _imported_paths(orchestrator, APP_ROOT)
        if tuple(path[:2]) == ("app", "adapters")
    }

    assert adapter_imports <= {
        "app.adapters.embeddings.base",
        "app.adapters.llm.base",
        "app.adapters.vectorstore.base",
        "app.adapters.pii.base",
        "app.adapters.tools.base",  # M6: the tool executor port
    }
    assert "app.adapters.pii.base" in adapter_imports  # the detector is used through its port


def test_the_new_core_modules_use_the_pii_and_llm_ports_not_the_implementations() -> None:
    allowed = {"app.adapters.llm.base", "app.adapters.pii.base"}
    for name in ("intent", "memory_rules", "summary", "direct_replies"):
        file = APP_ROOT / "core" / f"{name}.py"
        imported = {
            ".".join(path[:4])
            for path in _imported_paths(file, APP_ROOT)
            if tuple(path[:2]) == ("app", "adapters")
        }

        assert imported <= allowed, f"{name} imports {sorted(imported - allowed)}"
