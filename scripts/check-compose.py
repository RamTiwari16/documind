#!/usr/bin/env python3
"""Asserts the security invariants of docker-compose.yml that its header comment promises.

Usage:
    python3 scripts/check-compose.py <compose.json | docker-compose.yml>

CI passes the output of `docker compose --profile local-llm config --no-env-resolution --format json` (without the flag,
Compose v5 merges env_file into `environment` and drops the env_file key the checks read); locally you can pass the YAML
file directly (needs PyYAML, which the ai-service virtualenv has). Exits 1 and prints every violated invariant.
"""

import json
import sys
from pathlib import Path


def load(path: str) -> dict:
    text = Path(path).read_text(encoding="utf-8")
    if path.endswith(".json"):
        return json.loads(text)
    import yaml  # only needed for the raw compose file

    return yaml.safe_load(text)


def env_file_paths(service: dict) -> list[str]:
    """A service's env files with forward slashes: a string or a list in the raw file, a list of {"path": ...} in `config` output."""
    value = service.get("env_file") or []
    entries = value if isinstance(value, list) else [value]
    return [str(e.get("path", "") if isinstance(e, dict) else e).replace("\\", "/") for e in entries]


def env_keys(path) -> list[str]:
    """The setting names in an env file (`NAME=value` lines; comments skipped)."""
    return [line.split("=", 1)[0].strip() for line in path.read_text(encoding="utf-8").splitlines()
            if "=" in line and not line.lstrip().startswith("#")]


def is_context_token_key(key: str) -> bool:
    return key.startswith("Tools__") or key.upper().endswith("CONTEXT_TOKEN_KEY") or key.upper() == "TOOLS__CONTEXTTOKENKEY"


def is_root_secret(key: str) -> bool:
    """A setting that belongs to the root .env (the api, the broker, the database), never to ai-service/.env."""
    upper = key.upper()
    return (upper.startswith(("RABBITMQ", "MSSQL", "SEED_", "JWT", "CONNECTIONSTRINGS")) or is_context_token_key(key))


def host_ip(port) -> str | None:
    if isinstance(port, dict):  # `docker compose config --format json`
        return port.get("host_ip")
    parts = str(port).split(":")  # raw compose file: "127.0.0.1:1433:1433"
    return parts[0] if len(parts) == 3 else None


def _seconds(value) -> float:
    """A compose duration: "40s" / "1m30s" in the raw file, "40s" or nanoseconds in `config` output."""
    if value is None:
        return 10.0  # compose's default
    if isinstance(value, (int, float)):
        return value / 1e9 if value > 1e6 else float(value)
    total, number = 0.0, ""
    for char in str(value):
        if char.isdigit() or char == ".":
            number += char
        else:
            total += float(number or 0) * {"h": 3600, "m": 60, "s": 1}.get(char, 0)
            number = ""
    return total


def environment(service: dict) -> dict:
    env = service.get("environment") or {}
    if isinstance(env, list):
        env = dict(item.split("=", 1) for item in env)
    return env


def main(path: str) -> int:
    services = load(path)["services"]
    repo = Path(__file__).resolve().parent.parent

    def networks(name: str) -> set[str]:
        return set(services[name].get("networks") or ["default"])

    def neighbours(name: str) -> set[str]:
        return {other for other in services if other != name and networks(name) & networks(other)}

    results: list[tuple[str, bool]] = []

    def check(description: str, condition: bool) -> None:
        results.append((description, bool(condition)))

    # Who can reach whom (Docker networks are symmetric, so "neighbour" means "can talk to").
    check("frontend can reach only the api", neighbours("frontend") == {"api"})
    check("sqlserver can be reached only by the api and its one-shot init job", neighbours("sqlserver") == {"api", "sqlserver-init"})
    check("the sqlserver-init job can reach only sqlserver and the api shares its network", neighbours("sqlserver-init") <= {"sqlserver", "api"})
    check("rabbitmq can be reached only by the api and the worker", neighbours("rabbitmq") == {"api", "ai-worker"})
    check("qdrant can be reached only by the ai-service and the worker", neighbours("qdrant") <= {"ai-service", "ai-worker"})
    check("the ai-service can be reached only by the api and its own backends", neighbours("ai-service") <= {"api", "qdrant", "ollama"})
    check("the ai-service is reachable from the api", "api" in neighbours("ai-service"))
    check("the worker cannot reach the ai-service", "ai-service" not in neighbours("ai-worker"))
    check("the frontend cannot reach the ai-service", "ai-service" not in neighbours("frontend"))
    if "ollama" in services:
        check("ollama can be reached only by the ai-service", neighbours("ollama") <= {"ai-service"})
        check("ollama only runs under the local-llm profile", services["ollama"].get("profiles") == ["local-llm"])

    # Exposure.
    check("the ai-service publishes no host port", not services["ai-service"].get("ports"))
    published = [(name, port) for name, svc in services.items() for port in svc.get("ports", [])]
    check("every published port binds to 127.0.0.1", all(host_ip(port) == "127.0.0.1" for _, port in published))
    check("no service uses host networking or privileged mode",
          not any(svc.get("network_mode") == "host" or svc.get("privileged") for svc in services.values()))

    # Hardening of our own containers.
    for name in ("api", "ai-service", "ai-worker", "frontend", "sqlserver-init"):
        svc = services[name]
        check(f"{name} drops all capabilities and sets no-new-privileges",
              svc.get("cap_drop") == ["ALL"] and "no-new-privileges:true" in svc.get("security_opt", []))

    # Qdrant holds chunk text and folder ids: it must need a key, with CORS and telemetry off.
    qdrant_env = environment(services["qdrant"])
    check("qdrant requires an API key", bool(qdrant_env.get("QDRANT__SERVICE__API_KEY")))
    check("qdrant has CORS off", str(qdrant_env.get("QDRANT__SERVICE__ENABLE_CORS")).lower() == "false")
    check("qdrant has telemetry off", str(qdrant_env.get("QDRANT__TELEMETRY_DISABLED")).lower() == "true")

    # Ingestion (M2): the worker and the api get the broker login; the plain ai-service never talks to RabbitMQ.
    worker_env = environment(services["ai-worker"])
    check("the worker gets the broker login and the Qdrant key",
          all(worker_env.get(key) for key in ("RABBITMQ_USER", "RABBITMQ_PASSWORD", "QDRANT_API_KEY")))
    # The worker parses untrusted PDFs: whatever runs inside the parser must not find the Gemini key or the internal API key.
    check("the worker has no env_file (ai-service/.env holds the Gemini key)", not services["ai-worker"].get("env_file"))
    check("the worker receives neither the Gemini key nor the internal API key",
          not any(key.startswith(("GEMINI", "INTERNAL_API_KEY")) for key in worker_env))
    check("only the ai-service reads ai-service/.env", bool(services["ai-service"].get("env_file"))
          and not any(services[name].get("env_file") for name in services if name != "ai-service"))
    # The path too: pointed at the root .env, the ai-service would receive the JWT, context-token, broker and database secrets,
    # and every check below would still pass (CI reads `config --no-env-resolution`, so the file's keys are not in `environment`).
    ai_env_files = env_file_paths(services["ai-service"])
    check("the ai-service's env_file is ai-service/.env and nothing else",
          bool(ai_env_files) and all(path.endswith("ai-service/.env") for path in ai_env_files))
    ai_example = env_keys(repo / "ai-service" / ".env.example")
    check("ai-service/.env.example names no broker, database, JWT, seed or context-token setting",
          bool(ai_example) and not any(is_root_secret(key) for key in ai_example))
    check("the ai-service has the internal API key", bool(environment(services["ai-service"]).get("INTERNAL_API_KEY")))
    check("the worker gets time to finish its message before compose kills it",
          _seconds(services["ai-worker"].get("stop_grace_period")) >= 35)
    check("the ai-service does not receive broker credentials",
          not any(key.startswith("RABBITMQ") for key in environment(services["ai-service"])))

    def files_mount(name: str) -> dict:
        return next((v for v in services[name].get("volumes", []) if isinstance(v, dict) and v.get("target") == "/data/files"), {})

    check("the worker and the ai-service see the uploads read-only", all(files_mount(n).get("read_only") for n in ("ai-worker", "ai-service")))
    def volume_sources(name: str, target: str) -> set[str]:
        found = set()
        for v in services[name].get("volumes", []):
            if isinstance(v, dict) and v.get("target") == target:
                found.add(v.get("source"))
            elif isinstance(v, str) and v.split(":")[1:2] == [target]:
                found.add(v.split(":")[0])
        return found

    def mounts(name: str) -> list[tuple[str, str]]:
        """(source, target) of every volume of a service, for both the raw file and `docker compose config` output."""
        found = []
        for v in services[name].get("volumes", []):
            if isinstance(v, dict):
                found.append((str(v.get("source")), str(v.get("target"))))
            else:
                parts = str(v).split(":")
                found.append((parts[0], parts[1] if len(parts) > 1 else ""))
        return found

    # The worker parses hostile files: it mounts the uploads (read-only) and the model cache, nothing else (no Docker socket, no host path).
    check("the worker mounts only the uploads and the models volume",
          {source for source, _ in mounts("ai-worker")} == {"files-data", "models"})
    check("no service mounts the Docker socket or a host path of the Docker engine",
          not any("docker.sock" in source or "docker.sock" in target for name in services for source, target in mounts(name)))
    check("no service runs as root", all(str(services[name].get("user", "")).split(":")[0] not in ("root", "0") for name in services))

    def broker_user(name: str) -> str:
        env = {key: str(value) for key, value in environment(services[name]).items()}
        return env.get("RabbitMq__UserName") or env.get("RABBITMQ_USER") or ""

    check("the api and the worker never log in to the broker as guest",
          all(broker_user(name) and broker_user(name).lower() != "guest" for name in ("api", "ai-worker")))

    check("the api and the worker share one uploads volume",
          volume_sources("api", "/data/files") == volume_sources("ai-worker", "/data/files") != set())
    models = next((v for v in services["ai-service"].get("volumes", []) if isinstance(v, dict) and v.get("target") == "/models"), {})
    check("the ai-service sees the downloaded embedding model read-only", bool(models.get("read_only")))
    check("only the api can write the uploads", not files_mount("api").get("read_only") and bool(files_mount("api") or any(
        str(v).endswith(":/data/files") for v in services["api"].get("volumes", []))))

    # The data-protection key ring is a secret-ish asset (ADR-022): persisted for the api on a named volume, and no other service sees it.
    check("the api keeps its data-protection key ring on its own named volume",
          volume_sources("api", "/data/keys") == {"api-keys"}
          and str(environment(services["api"]).get("DataProtection__KeysPath", "")) == "/data/keys"
          and not any(source == "api-keys" for name in services if name != "api" for source, _ in mounts(name)))

    # Secrets must stay out of places they do not belong.
    for name in ("api", "frontend"):
        env = environment(services[name])
        check(f"{name} does not receive the Gemini or Qdrant keys",
              not any(key.startswith(("GEMINI", "QDRANT")) for key in env))
    api_env = {key: str(value) for key, value in environment(services["api"]).items()}
    connection = api_env.get("ConnectionStrings__Default", "")
    login = connection.split("User Id=")[1].split(";")[0] if "User Id=" in connection else ""
    check("the api connects to the database as the least-privilege login, never as sa", login == "documind_app")
    # In CI the file is `docker compose config` output, where ${MSSQL_SA_PASSWORD} is already replaced by its value, so a name check
    # alone would be vacuous: also compare against the resolved sa password taken from the sqlserver service itself.
    sa_password = str(environment(services["sqlserver"]).get("MSSQL_SA_PASSWORD", ""))
    check("the api never receives the sa password (by name or by value)",
          "SQLCMDPASSWORD" not in api_env
          and not any("MSSQL_SA_PASSWORD" in value for value in api_env.values())
          and not (len(sa_password) >= 8 and any(sa_password in value for value in api_env.values())))
    check("the api has a JWT signing key, demo-user passwords and migrations enabled",
          bool(api_env.get("Jwt__SigningKey")) and all(api_env.get(f"Seed__{who}Password") for who in ("Admin", "Manager", "Viewer"))
          and api_env.get("Database__MigrateOnStartup", "").lower() == "true")
    check("the api answers only to named hosts (no wildcard AllowedHosts)",
          bool(api_env.get("AllowedHosts")) and "*" not in api_env.get("AllowedHosts", "*"))
    check("the api CORS origin is the local Angular app, no wildcard",
          api_env.get("Cors__AllowedOrigins__0", "*") == "http://localhost:4200")

    # The API believes X-Forwarded-For only from the frontend's fixed address (a /32), so nobody else can spoof a client IP.
    frontend_net = services["frontend"].get("networks")
    frontend_ip = frontend_net.get("edge", {}).get("ipv4_address") if isinstance(frontend_net, dict) else None
    check("the api trusts forwarded headers only from the frontend's fixed address",
          bool(frontend_ip) and api_env.get("ForwardedHeaders__TrustedNetworks__0") == f"{frontend_ip}/32"
          and "ForwardedHeaders__TrustedNetworks__1" not in api_env)

    # M6 (tools): the API signs and validates the context tokens with its own key; the ai-service only forwards them and calls back through
    # the `ai` network; nothing else holds the key, the worker still has no secrets, and nginx never proxies the internal route.
    def source(value: str) -> str:
        """The variable a raw compose value reads (`${NAME:?...}` -> NAME); in `docker compose config` output the value itself."""
        return value[2:].split(":")[0].split("}")[0] if value.startswith("${") else value

    tools_key = api_env.get("Tools__ContextTokenKey", "")
    other_keys = {source(api_env.get(name, "")) for name in ("Jwt__SigningKey", "AiService__InternalApiKey")}
    check("the api has its own context-token key (Tools__ContextTokenKey), different from the JWT signing key and the internal API key",
          bool(tools_key) and source(tools_key) not in other_keys)
    # Exact names, not a CONTEXT_TOKEN substring: that also matched the ai-service's BUDGET_USER_CONTEXT_TOKENS (a token budget).
    check("only the api receives the context-token key (not the ai-service, the worker or the frontend)",
          not any(is_context_token_key(key) for name in services if name != "api" for key in environment(services[name])))
    check("the ai-service calls the tools back at the api (TOOLS_BASE_URL=http://api:8080) and can reach it",
          str(environment(services["ai-service"]).get("TOOLS_BASE_URL")) == "http://api:8080" and "api" in neighbours("ai-service"))
    check("the worker still gets no tool, key or token setting at all",
          not any(key.startswith(("TOOLS", "INTERNAL_API_KEY", "GEMINI")) or "CONTEXT_TOKEN" in key.upper() for key in worker_env))
    nginx_conf = (repo / "frontend" / "nginx.conf").read_text(encoding="utf-8")
    check("nginx has no /internal route (the tool endpoint is reachable from the ai-service only)", "/internal" not in nginx_conf)
    env_example = {line.split("=", 1)[0]: line.split("=", 1)[1].strip() for line in
                   (repo / ".env.example").read_text(encoding="utf-8").splitlines() if "=" in line and not line.lstrip().startswith("#")}
    check("the example env file leaves TOOLS_CONTEXT_TOKEN_KEY empty (no placeholder secret)", env_example.get("TOOLS_CONTEXT_TOKEN_KEY") == "")

    init = services["sqlserver-init"]
    check("the sqlserver-init job runs once (no restart), publishes no port and sits only on the data network",
          init.get("restart") in ("no", False, None) and not init.get("ports") and set(init.get("networks") or []) == {"data"})
    check("the api waits for sqlserver-init to finish successfully",
          (services["api"].get("depends_on") or {}).get("sqlserver-init", {}).get("condition") == "service_completed_successfully")

    failed = [description for description, ok in results if not ok]
    for description, ok in results:
        print(("PASS  " if ok else "FAIL  ") + description)
    print(f"\n{len(results) - len(failed)}/{len(results)} invariants hold")
    return 1 if failed else 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    sys.exit(main(sys.argv[1]))
