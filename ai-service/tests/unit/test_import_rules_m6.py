"""M6 P12: ports and adapters for the new modules: `core/` and `services/` import no concrete
adapter, only the ports (`adapters/tools/base.py` is the new one); the HTTP client lives in one
adapter file; the ingestion worker still cannot reach any of it."""

import re

from tests.unit.test_import_rules import (
    APP_ROOT,
    PROTECTED_PACKAGES,
    _files_importing,
    _import_closure,
    _imported_paths,
    find_forbidden_imports,
)

M6_CORE_MODULES = ("routing", "tools", "tool_loop")
M6_PROMPTS = ("tool_choice.v1.j2", "tools_answer.v1.j2", "system_tools.v1.j2")


def test_the_m6_modules_exist_where_the_plan_puts_them() -> None:
    for name in M6_CORE_MODULES:
        assert (APP_ROOT / "core" / f"{name}.py").is_file(), name
    assert (APP_ROOT / "services" / "tool_turn.py").is_file()
    for name in ("__init__", "base", "http_executor"):
        assert (APP_ROOT / "adapters" / "tools" / f"{name}.py").is_file(), name
    for name in M6_PROMPTS:
        assert (APP_ROOT / "prompts" / name).is_file(), name


def test_core_and_services_still_import_no_concrete_adapter() -> None:
    assert find_forbidden_imports(APP_ROOT, PROTECTED_PACKAGES) == []


def test_core_and_services_import_only_the_tool_port_never_the_http_executor() -> None:
    protected = [*(APP_ROOT / "core").rglob("*.py"), *(APP_ROOT / "services").rglob("*.py")]
    imported = {
        ".".join(path[:4])
        for file in protected
        for path in _imported_paths(file, APP_ROOT)
        if tuple(path[:3]) == ("app", "adapters", "tools")
    }

    assert imported == {"app.adapters.tools.base"}


def test_httpx_is_imported_by_the_ollama_adapter_and_the_tool_executor_only() -> None:
    assert _files_importing("httpx") == {
        "adapters/llm/ollama.py",
        "adapters/tools/http_executor.py",
    }


def test_only_the_composition_root_builds_the_http_tool_executor() -> None:
    importers = {
        file.relative_to(APP_ROOT).as_posix()
        for file in APP_ROOT.rglob("*.py")
        if any(
            path[:4] == ["app", "adapters", "tools", "http_executor"]
            for path in _imported_paths(file, APP_ROOT)
        )
    }

    assert importers == {"chat_composition.py"}


def test_the_tool_adapters_never_import_services_core_logic_or_the_api() -> None:
    for file in (APP_ROOT / "adapters" / "tools").rglob("*.py"):
        for path in _imported_paths(file, APP_ROOT):
            assert tuple(path[:2]) not in {("app", "services"), ("app", "api")}, (
                f"{file.relative_to(APP_ROOT)} imports {'.'.join(path)}"
            )


def test_the_routing_table_is_pure() -> None:
    imported = {
        ".".join(path[:2]) for path in _imported_paths(APP_ROOT / "core" / "routing.py", APP_ROOT)
    }

    assert not imported & {"app.api", "app.services", "app.chat_composition", "app.main"}
    source = (APP_ROOT / "core" / "routing.py").read_text(encoding="utf-8")
    assert not re.search(r"^\s*(import|from)\s+(os|httpx|asyncio|logging)\b", source, re.MULTILINE)


def test_the_ingestion_worker_cannot_reach_the_tool_code() -> None:
    closure = _import_closure("app.worker")

    assert not {name for name in closure if name.startswith("app.adapters.tools")}
    assert not closure & {"app.core.tools", "app.core.tool_loop", "app.services.tool_turn"}
