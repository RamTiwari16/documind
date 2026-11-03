#!/usr/bin/env python3
"""Asserts the security invariants of docker-compose.yml that its header comment promises.

Usage:
    python3 scripts/check-compose.py <compose.json | docker-compose.yml>

CI passes the output of `docker compose --profile local-llm config --format json`; locally you can pass the YAML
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


def host_ip(port) -> str | None:
    if isinstance(port, dict):  # `docker compose config --format json`
        return port.get("host_ip")
    parts = str(port).split(":")  # raw compose file: "127.0.0.1:1433:1433"
    return parts[0] if len(parts) == 3 else None


def environment(service: dict) -> dict:
    env = service.get("environment") or {}
    if isinstance(env, list):
        env = dict(item.split("=", 1) for item in env)
    return env


def main(path: str) -> int:
    services = load(path)["services"]

    def networks(name: str) -> set[str]:
        return set(services[name].get("networks") or ["default"])

    def neighbours(name: str) -> set[str]:
        return {other for other in services if other != name and networks(name) & networks(other)}

    results: list[tuple[str, bool]] = []

    def check(description: str, condition: bool) -> None:
        results.append((description, bool(condition)))

    # Who can reach whom (Docker networks are symmetric, so "neighbour" means "can talk to").
    check("frontend can reach only the api", neighbours("frontend") == {"api"})
    check("sqlserver can be reached only by the api", neighbours("sqlserver") == {"api"})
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
    for name in ("api", "ai-service", "ai-worker", "frontend"):
        svc = services[name]
        check(f"{name} drops all capabilities and sets no-new-privileges",
              svc.get("cap_drop") == ["ALL"] and "no-new-privileges:true" in svc.get("security_opt", []))

    # Qdrant holds chunk text and folder ids: it must need a key, with CORS and telemetry off.
    qdrant_env = environment(services["qdrant"])
    check("qdrant requires an API key", bool(qdrant_env.get("QDRANT__SERVICE__API_KEY")))
    check("qdrant has CORS off", str(qdrant_env.get("QDRANT__SERVICE__ENABLE_CORS")).lower() == "false")
    check("qdrant has telemetry off", str(qdrant_env.get("QDRANT__TELEMETRY_DISABLED")).lower() == "true")

    # Secrets must stay out of places they do not belong.
    for name in ("api", "frontend"):
        env = environment(services[name])
        check(f"{name} does not receive the Gemini or Qdrant keys",
              not any(key.startswith(("GEMINI", "QDRANT")) for key in env))
    check("the api does not connect to the database as sa (until M1 adds a least-privilege login)",
          not any("User Id=sa" in str(v) for v in environment(services["api"]).values()))

    failed = [description for description, ok in results if not ok]
    for description, ok in results:
        print(("PASS  " if ok else "FAIL  ") + description)
    print(f"\n{len(results) - len(failed)}/{len(results)} invariants hold")
    return 1 if failed else 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    sys.exit(main(sys.argv[1]))
