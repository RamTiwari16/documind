# Dependencies and licences

Rule (spec section 2.1): free tools only, open-source or free editions, licence checked **before** a dependency is added.
Banned: MediatR v13+, AutoMapper v15+, FluentAssertions v8+, MassTransit v9+ (commercial); PyMuPDF (AGPL); LangChain and
LlamaIndex (avoided on purpose).

Licences below were read from package metadata on 2026-11-03 (M0), 2026-11-04 (M1) and 2026-11-12 (M2) (NuGet nuspec, npm `package.json`,
Python distribution metadata, PyPI for packages that are not installed locally), not from memory. Only **direct** dependencies are listed for .NET and npm; the
Python table lists every package in `uv.lock`. Add a row in the same commit that adds a dependency.

## .NET (`backend/Directory.Packages.props`)

| Package | Version | Licence | Used for |
|---|---|---|---|
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.14 | MIT | `IServiceCollection` for handler registration (Application depends on this, not on the ASP.NET Core framework) |
| Serilog.AspNetCore | 10.0.0 | Apache-2.0 | Structured JSON logging (Api) |
| Serilog.Formatting.Compact | 3.0.0 | Apache-2.0 | `RenderedCompactJsonFormatter`, used directly in Program.cs |
| Microsoft.EntityFrameworkCore | 10.0.14 | MIT | `DbSet<T>` in `IAppDbContext` (Application references only this provider-neutral package) |
| Microsoft.EntityFrameworkCore.SqlServer | 10.0.14 | MIT | SQL Server provider (Infrastructure). Brings Microsoft.Data.SqlClient 6.1.7 (MIT) |
| Microsoft.EntityFrameworkCore.Design | 10.0.14 | MIT | Design-time only (`dotnet ef migrations`); `PrivateAssets=all`, never flows to consumers |
| Microsoft.AspNetCore.Identity.EntityFrameworkCore | 10.0.14 | MIT | ASP.NET Core Identity tables and `UserManager` (Infrastructure) |
| Microsoft.AspNetCore.Authentication.JwtBearer | 10.0.14 | MIT | Bearer token validation (Api) |
| Microsoft.AspNetCore.OpenApi | 10.0.14 | MIT | The OpenAPI document (Api, M4, ADR-015). Brings Microsoft.OpenApi 2.x (MIT) |
| Scalar.AspNetCore | 3.0.1 | MIT | API reference UI; mapped only when `OpenApi:Enabled=true` (Api, M4, ADR-015) |
| Microsoft.IdentityModel.JsonWebTokens | 8.19.2 | MIT | Creates the access JWT (Infrastructure); same version family JwtBearer uses |
| FluentValidation | 12.2.0 | Apache-2.0 | A validator for every command and query (Application) |
| System.Security.Cryptography.Pkcs | 10.0.14 | MIT | **Security pin**: transitive dependency of the SQL client at 9.0.11, which has GHSA-2fmv-rv2c-59x7 and GHSA-846f-f764-76mx (fixed in 10.0.13). Remove once the parent moves past it |
| Microsoft.NET.Test.Sdk | 18.11.0 | MIT | Test host |
| xunit | 2.9.3 | Apache-2.0 | Test framework (v2, see M0 plan) |
| xunit.runner.visualstudio | 3.1.4 | Apache-2.0 | Test discovery |
| coverlet.collector | 10.1.0 | MIT | Coverage |
| NSubstitute | 6.2.0 | BSD-3-Clause | Fakes for ports and the DbContext (Application unit tests) |
| MockQueryable.NSubstitute | 10.0.13 | MIT (licence file in the package) | Async LINQ over list-backed `DbSet`s, so handlers are tested without a database |
| Testcontainers.MsSql | 4.16.0 | MIT | SQL Server container for integration tests where LocalDB and `DOCUMIND_TEST_SQLSERVER` are absent (CI) |
| RabbitMQ.Client | 7.2.2 | Apache-2.0 OR MPL-2.0 (nuspec) | AMQP client in Infrastructure: publisher with confirms, status consumer (M2) |
| Testcontainers.RabbitMq | 4.16.0 | MIT | RabbitMQ container for the broker tests where `DOCUMIND_TEST_RABBITMQ` is absent (CI, or a machine with Docker) |
| Shouldly | 4.3.0 | BSD-3-Clause | Assertions (FluentAssertions v8+ is commercial) |
| NetArchTest.Rules | 1.3.2 | MIT (per GitHub repo; the nuspec has no licence field) | Architecture tests. Last upstream push 2024-07; watch for abandonment |
| Microsoft.AspNetCore.Mvc.Testing | 10.0.14 | MIT | `WebApplicationFactory` integration tests |

## Python (`ai-service/uv.lock`)

Direct: fastapi, uvicorn[standard], pydantic-settings, aio-pika, pypdf, qdrant-client, google-genai, jinja2, httpx (runtime); sentence-transformers and
torch (optional extra `embeddings`, installed by the Docker image only); pytest, pytest-asyncio, pytest-cov, pyyaml, reportlab, respx, ruff, mypy (dev).

| Package | Version | Licence |
|---|---|---|
| fastapi | 0.162.0 | MIT |
| starlette | 1.10.0 | BSD-3-Clause |
| uvicorn | 0.54.0 | BSD-3-Clause |
| uvloop (Linux/macOS only, via `uvicorn[standard]`) | 0.23.0 | MIT OR Apache-2.0 |
| pydantic / pydantic-core | 2.14.2 / 2.50.2 | MIT |
| pydantic-settings | 2.16.2 | MIT |
| python-dotenv | 1.2.4 | BSD-3-Clause |
| httpx / httpcore / h11 / anyio / idna | 0.28.1 / 1.0.9 / 0.16.0 / 4.16.0 / 3.20 | BSD-3-Clause / MIT |
| certifi | 2026.10.23 | MPL-2.0 (file-level copyleft; unmodified use is fine) |
| click, colorama, httptools, watchfiles, websockets, PyYAML | – | BSD-3-Clause / MIT |
| opentelemetry-api | 1.45.2 | Apache-2.0 |
| typing-extensions / typing-inspection / annotated-types / annotated-doc | – | PSF-2.0 / MIT |
| pytest / pytest-asyncio / pytest-cov / coverage | 9.2.0 / 1.4.1.post1 / 7.1.0 / 7.17.1 | MIT / Apache-2.0 / MIT / Apache-2.0 |
| pluggy, iniconfig, packaging, Pygments | – | MIT / Apache-2.0 OR BSD-2-Clause / BSD-2-Clause |
| ruff | 0.17.3 | MIT |
| mypy / mypy-extensions / librt / ast_serialize | 2.4.1 / 1.1.0 / 0.16.0 / 0.13.1 | MIT |
| pathspec | 1.1.1 | MPL-2.0 (dev only, via mypy) |

No GPL / AGPL packages in the tree.

**M2 additions** (read from PyPI metadata for the exact locked versions on 2026-11-12). "runtime" ships in the API image; the `embeddings`
extra (the local e5 model: sentence-transformers and torch, with torch pinned to the CPU wheel index so the image does not carry about 3 GB
of CUDA libraries) is installed by the Docker image but not by `uv sync`, so unit tests and CI unit jobs stay light.

| Package | Version | Licence | Scope |
|---|---|---|---|
| aio-pika | 10.2.3 | Apache-2.0 | runtime |
| aiormq | 7.2.5 | Apache-2.0 | runtime |
| charset-normalizer | 3.5.2 | MIT | dev |
| cloudpickle | 3.1.2 | BSD | `embeddings` extra |
| filelock | 4.2.10 | MIT | `embeddings` extra |
| fsspec | 2026.9.0 | BSD-3-Clause | `embeddings` extra |
| grpcio | 1.85.1 | Apache-2.0 | runtime |
| h2 | 4.4.1 | MIT | runtime |
| hf-xet | 1.8.0 | Apache-2.0 | `embeddings` extra |
| hpack | 4.2.0 | MIT | runtime |
| httpcore2 | 2.16.0 | BSD-3-Clause | `embeddings` extra |
| httpx2 | 2.16.0 | BSD-3-Clause | `embeddings` extra |
| httpx2-jsfetch | 1.0 | BSD-3-Clause | `embeddings` extra |
| huggingface-hub | 2.4.0 | Apache-2.0 | `embeddings` extra |
| hyperframe | 6.1.0 | MIT | runtime |
| jinja2 | 3.1.6 | BSD-3-Clause | runtime (prompt templates, M3; was only a transitive of the extra) |
| joblib | 1.6.0 | BSD-3-Clause | `embeddings` extra |
| markdown-it-py | 4.3.0 | MIT | `embeddings` extra |
| markupsafe | 3.0.4 | BSD-3-Clause | `embeddings` extra |
| mdurl | 0.1.2 | MIT | `embeddings` extra |
| mpmath | 1.3.0 | BSD | `embeddings` extra |
| multidict | 7.2.1 | Apache-2.0 | runtime |
| narwhals | 2.28.0 | MIT | `embeddings` extra |
| networkx | 3.7 | BSD-3-Clause | `embeddings` extra |
| numpy | 2.4.6 | BSD-3-Clause AND 0BSD AND MIT AND Zlib AND CC0-1.0 | runtime |
| pamqp | 5.0.0 | BSD-3-Clause | runtime |
| pillow | 13.0.0 | MIT-CMU (HPND-style, permissive) | dev |
| portalocker | 4.4.2 | BSD-3-Clause | runtime |
| propcache | 0.5.4 | Apache-2.0 | runtime |
| protobuf | 7.36.2 | BSD-3-Clause | runtime |
| pypdf | 7.0.1 | BSD-3-Clause | runtime |
| qdrant-client | 1.20.0 | Apache-2.0 | runtime |
| regex | 2026.11.9 | Apache-2.0 AND CNRI-Python | `embeddings` extra |
| reportlab | 5.1.0 | BSD | dev |
| rich | 15.0.0 | MIT | `embeddings` extra |
| safetensors | 0.8.0 | Apache-2.0 | `embeddings` extra |
| scikit-learn | 1.9.1 | BSD-3-Clause | `embeddings` extra |
| scipy | 1.18.1 | BSD | `embeddings` extra |
| sentence-transformers | 6.3.0 | Apache-2.0 | `embeddings` extra |
| setuptools | 84.2.1 | MIT | `embeddings` extra |
| shellingham | 1.5.4 | ISC | `embeddings` extra |
| sympy | 1.14.0 | BSD | `embeddings` extra |
| threadpoolctl | 3.8.0 | BSD-3-Clause | `embeddings` extra |
| tokenizers | 0.23.3 | Apache-2.0 | `embeddings` extra |
| torch | 2.15.0+cpu | Apache-2.0 AND Apache-2.0 WITH LLVM-exception AND BSD-2-Clause AND BSD-3-Clause AND BSL-1.0 AND ISC AND MIT AND Zlib | `embeddings` extra |
| tqdm | 4.70.1 | MPL-2.0 AND MIT | `embeddings` extra |
| transformers | 5.22.2 | Apache-2.0 | `embeddings` extra |
| truststore | 0.10.5 | MIT | `embeddings` extra |
| typer | 0.29.1 | MIT | `embeddings` extra |
| urllib3 | 2.8.0 | MIT | runtime |
| yarl | 1.25.1 | Apache-2.0 | runtime |

Notes: `httpx2`, `httpcore2` and `httpx2-jsfetch` are the Pydantic team's maintained successor to httpx, required by the newer
`huggingface-hub` (extra only; `httpx2-jsfetch` is its Pyodide transport and is never imported on Linux). `regex` is Apache-2.0 with the
CNRI-Python licence for part of its code; `tqdm` is MPL-2.0 AND MIT (file-level copyleft, unmodified use is fine); `pillow` is MIT-CMU (a
permissive HPND-style licence).

**M3 additions** (read from the locked packages' metadata by the build; the AI service now calls Gemini and Ollama and renders prompts).
`httpx` moved from dev to runtime (the Ollama adapter), `respx` (dev) fakes HTTP in the adapter tests. `google-genai` is confined to
`app/adapters/llm/gemini.py`; its API was checked against the installed 3.3.0 sources and the official reference, not from memory.

| Package | Version | Licence | Scope |
|---|---|---|---|
| google-genai | 3.3.0 | Apache-2.0 | runtime (Gemini adapter) |
| google-auth | 2.62.2 | Apache-2.0 | runtime (via google-genai) |
| requests | 2.34.2 | Apache-2.0 | runtime (via google-auth) |
| tenacity | 9.1.4 | Apache-2.0 | runtime (via google-genai) |
| distro | 1.9.0 | Apache-2.0 | runtime (via google-genai) |
| sniffio | 1.3.1 | MIT OR Apache-2.0 | runtime (via google-genai) |
| cryptography | 50.0.2 | Apache-2.0 OR BSD-3-Clause | runtime (via google-auth) |
| cffi / pycparser | 2.1.1 / 3.12 | MIT / BSD-3-Clause | runtime (via cryptography) |
| pyasn1 / pyasn1-modules | 0.6.5 / 0.4.2 | BSD-2-Clause / BSD | runtime (via google-auth) |
| respx | 0.23.1 | BSD-3-Clause | dev |
| markdown-it-py | 4.3.0 | MIT | dev (pinned in the dev group in M3: the output filter's tests ask a CommonMark parser whether the filtered text still renders a link or image; it was already locked as a transitive of the `embeddings` extra) |
| mdurl | 0.1.2 | MIT | dev (via markdown-it-py) |

**M5 additions (PII detection, ADR-018).** Licences read from the installed packages' metadata (`importlib.metadata`, License-Expression, else the
`License` field or Trove classifier) on 2026-11-23, after `uv lock` added 19 packages and `uv sync` installed them. None is GPL or AGPL. `presidio-analyzer` is
imported by `app/adapters/pii/presidio_detector.py` only, and only with a blank spaCy pipeline: no spaCy model is downloaded, no `presidio-anonymizer`.
The detector was checked against the installed 2.2.366 sources (`SpacyNlpEngine`, `EmailRecognizer`, `PhoneRecognizer`, `InAadhaarRecognizer`, `InPanRecognizer`).

| Package | Version | Licence | Scope |
|---|---|---|---|
| presidio-analyzer | 2.2.366 (pinned) | MIT | runtime (PII detector); direct |
| spacy | 3.8.18 | MIT | runtime (via presidio-analyzer; `spacy.blank("en")` only) |
| thinc / blis | 8.3.14 / 1.3.4 | MIT / BSD | runtime (via spacy) |
| cymem / preshed / murmurhash | 2.0.16 / 3.0.13 / 1.0.16 | MIT | runtime (via spacy) |
| srsly / catalogue / confection | 2.5.6 / 2.0.10 / 1.3.4 | MIT | runtime (via spacy) |
| wasabi / spacy-legacy / spacy-loggers / weasel | 1.1.3 / 3.0.12 / 1.0.5 / 1.0.1 | MIT | runtime (via spacy) |
| cloudpathlib | 0.26.0 | MIT | runtime (via weasel) |
| smart-open | 10.0.0 | MIT | runtime (via weasel) |
| wrapt | 2.5.2 | BSD-2-Clause | runtime (via smart-open) |
| phonenumbers | 9.0.44 | Apache-2.0 | runtime (via presidio-analyzer) |
| tldextract | 5.4.0 | BSD-3-Clause | runtime (via presidio-analyzer; used offline: `suffix_list_urls=()`, no cache directory) |
| requests-file | 3.0.1 | Apache-2.0 | runtime (via tldextract) |

Already locked (embeddings extra, see above) and now also needed by the runtime: `typer`, `rich`, `shellingham`, `tqdm`, `regex`, `pyyaml`, `setuptools`.
`numpy` moved from 2.5.4 to 2.4.6 in `uv.lock`. **Reason: `presidio-analyzer` 2.2.366 declares `numpy>=1.19.0,<2.5.0`** (found by reading the installed package metadata; spaCy, thinc and blis allow numpy below 3). `uv lock --upgrade-package numpy` cannot move it. The `embeddings` extra is unaffected: numpy is the only package whose version changed in `uv.lock`, the torch, `sentence-transformers`, scipy and scikit-learn pins are the same, and `uv lock` found one resolution that satisfies all of them. Revisit when a Presidio release lifts the cap.

Installed size added to the venv: about 156 MiB on Windows (spacy 91 MiB, phonenumbers 23 MiB, blis 22 MiB, thinc 11 MiB, srsly 4 MiB, presidio-analyzer 2 MiB,
the rest under 1 MiB each; measured with `du` on the Windows `.venv`, bytecode included). The effect on the Linux Docker image is **not measured** (the
image was not built in this session); measure it after the first M5 build and record it here.

.NET: M3 added no NuGet package (SSE is read with `System.Net.ServerSentEvents`, part of the .NET 10 shared framework).

Follow-up: Starlette warns that `TestClient` with `httpx` is deprecated in favour of `httpx2`. Its licence was checked on 2026-11-12
(BSD-3-Clause), so the switch is allowed; do it when convenient (tests only, no runtime impact today).

## npm (`frontend/package.json`)

Licences read from each package's `package.json` on 2026-11-17 (M4). `npm audit --omit=dev --audit-level=high` (what ships) exits 0. The full
`npm audit` is not clean any more: a high advisory published the same day, **picomatch ReDoS (GHSA-fc5q-39xc-vjpf, no fix available)**, reaches the
build and test tooling through `@angular/build`, the CLI, orval, vitest and `eslint-plugin-boundaries`, and a moderate one in minimatch (nine moderate before it).
None is in a package that ships. CI therefore gates on the runtime dependencies and reports the tooling as a non-blocking step until a fix exists:
**revisit when picomatch has a fixed release** (a time-boxed exception, an owner decision). A **critical** advisory anywhere in the tree still fails the build (`npm audit --audit-level=critical`, exit 0 today), so the non-blocking step cannot hide a worse one.
**2026-12-09:** both gates failed in CI on new advisories: `dompurify` below 3.5.0 (high, ships; GHSA-hrxw-jjj6-2g2j, SAFE_FOR_TEMPLATES and re-parsed output, neither of which we use) and
`cross-spawn` below 7.1.1 (critical, tooling only, through eslint and orval). `dompurify` is now 3.5.1 (below); `cross-spawn` is 7.1.2 through the lock file only (a
transitive dependency, MIT, within its parents' ranges). Both gates exit 0 again.

| Package | Version | Licence | Used for |
|---|---|---|---|
| @angular/* (common, compiler, core, forms, platform-browser, router, build, cli, compiler-cli) | 22.2.x | MIT | The framework |
| @angular/material, @angular/cdk | 22.2.7 | MIT | UI components (M4); no icon font and no web font (CSP), icons are inline SVG |
| ngx-markdown | 22.1.1 | MIT | Markdown to HTML for answers (M4, ADR-014); only the parser is used. Its optional peer `marked-katex-extension` is **not** installed and is declared external in `angular.json` |
| marked | 18.2.1 | MIT | The Markdown parser (peer of ngx-markdown) |
| dompurify | 3.5.1 | MPL-2.0 OR Apache-2.0 | The sanitiser every answer goes through (M4, ADR-014) |
| ogl | 1.0.11 | Unlicense (public domain; read from the installed `package.json`, 2026-11-18) | A small WebGL library (no dependencies, no install scripts, `sideEffects: false`, ships its own types) for the thinking orb in the chat and on the sign-in card (ADR-016). Loaded as its own lazy chunk (about 51 kB; nginx here does not compress, compressed it would be about 15 kB) only when an orb is first shown. The **shader** in `orb-engine.ts` is adapted from a component the owner supplied; its author and licence are **not stated and were not verified** (ADR-016 decision 4): confirm the right to publish it before the repository goes public, or replace the shader |
| Feather moon icon | (one path) | MIT | The moon in the day and night toggle (`core/theme/theme-toggle.component.ts`) is the Feather icon set's `moon` path, copied inline (no package installed); the sun is drawn from a circle and eight lines. The MIT notice: Copyright (c) 2013-2017 Cole Bemis |
| orval | 8.48.0 | MIT | Generates the API client from the OpenAPI snapshot (dev, M4, ADR-015) |
| @vitest/coverage-v8 | 5.1.0 | MIT | Coverage for the unit tests (dev, M4); `npm test` fails below 80% statements, lines and functions for `core/` and `data-access/` |
| @playwright/test | 1.65.1 | Apache-2.0 | End-to-end tests (dev, M4). Downloads a Chromium build for the tests only; nothing is redistributed |
| @types/node | 24.10.1 | MIT | Types for the e2e code and the tool scripts (dev) |
| rxjs | 7.8.2 | Apache-2.0 | Streams |
| tslib | 2.9.1 | 0BSD | TypeScript helpers |
| typescript | 6.0.3 | Apache-2.0 | Compiler |
| vitest / jsdom | 5.1.0 / 30.1.3 | MIT | Unit tests |
| eslint / @eslint/js | 10.14.0 / 10.0.1 | MIT | Lint |
| angular-eslint / typescript-eslint | 22.6.0 / 8.71.0 | MIT | Lint rules |
| eslint-plugin-boundaries | 7.4.1 | MIT | Folder boundaries (spec 4.4) |
| prettier | 3.9.10 | MIT | Formatting (also formats the generated client) |

Not an npm package: the Material Icons **paths** used by `shared/ui/icon.component.ts` (send, stop, upload, delete, refresh, warning, add) are
Apache-2.0 (Google Material Icons); they are drawn inline, no font or image is loaded.

## Evaluation suite (M7, `ai-service/eval`, ADR-021)

**DeepEval 4.3.6 (Apache-2.0)** is the judge of faithfulness and answer relevance (spec component 20). It is **deliberately not in `uv.lock` or `pyproject.toml`**:
it pins `click<8.4` and `rich<15`, which made `uv lock` downgrade `click`, `rich`, `huggingface-hub` and `transformers`, packages of the production image. It is
installed on top of the locked environment from its own **hash-pinned file** (`ai-service/eval/requirements-deepeval.txt`: the whole closure with `--hash` entries, shared
packages held at their `uv.lock` versions; `uv pip install --require-hashes --no-deps -r ...`), and `pip-audit` runs over that file in CI. The unit tests and the service
image never need it. Its telemetry and its `.env` autoloading are switched off in code (`DEEPEVAL_TELEMETRY_OPT_OUT=YES`, `DEEPEVAL_DISABLE_DOTENV=1`) and its pytest plugin is
disabled in `pyproject.toml` (`-p no:deepeval`). No LangChain or LlamaIndex is in its tree (resolved with uv, 81 packages in all). Licences read from the installed
package metadata on 2026-11-27. The ones that are not already in `uv.lock`:

| Package | Version | Licence |
|---|---|---|
| deepeval | 4.3.6 | Apache-2.0 |
| confident-trace | 0.1.15 | Apache-2.0 (licence file in the wheel) |
| openai | 3.60.0 | Apache-2.0 |
| posthog | 7.91.4 | MIT |
| aiohttp / aiohappyeyeballs / aiosignal / frozenlist | 3.14.5 / 2.7.1 / 1.4.0 / 1.8.0 | Apache-2.0 AND MIT / PSF-2.0 / Apache-2.0 / Apache-2.0 |
| asgiref | 3.13.0 | BSD-3-Clause |
| attrs / backoff / jiter / nest-asyncio | 26.1.0 / 2.2.1 / 0.19.0 / 1.6.0 | MIT / MIT / MIT / BSD |
| googleapis-common-protos | 1.76.0 | Apache-2.0 |
| opentelemetry-exporter-otlp-proto-grpc / -http / -common, opentelemetry-proto | 1.45.2 | Apache-2.0 |
| opentelemetry-sdk, opentelemetry-semantic-conventions, opentelemetry-instrumentation (+ -asgi, -util-http, exporter-http-transport, exporter-otlp-common) | 1.45.2 / 0.66b2 | Apache-2.0 |
| prompt-toolkit / questionary / wcwidth | 3.0.53 / 2.1.1 / 0.9.5 | BSD-3-Clause / MIT / MIT |
| pyfiglet / tabulate / wheel | 1.0.4 / 0.9.0 / 0.48.0 | MIT |
| pytest-repeat / pytest-rerunfailures | 0.9.4 / 16.7 | MPL-2.0 (file-level copyleft; unmodified use is fine) |
| pytest-xdist / execnet | 3.8.0 / 2.1.2 | MIT |

**PyYAML 6.0.3 (MIT)** was already in `uv.lock` (via `uvicorn[standard]`); M7 declares it directly in the dev group because `eval/thresholds.py` reads
`eval/thresholds.yaml` with it. `reportlab` (dev group) also builds the evaluation corpus PDFs.

## Tools and container images

| Item | Version | Licence / terms |
|---|---|---|
| uv | 0.13.7 | MIT OR Apache-2.0 |
| dotnet-ef (local tool, `backend/.config/dotnet-tools.json`) | 10.0.14 | MIT |
| gitleaks (CI secret scan, official container image `zricethezav/gitleaks`) | v8.30.1 | MIT (the GitHub Action wrapper is not OSI-licensed, so it is not used) |
| pip-audit (CI, via `uvx`) | 2.10.1 | Apache-2.0 |
| sqlcmd / mssql-tools18 (inside the SQL Server image, for `sqlserver-init`) | 18 | Microsoft EULA, container use only, not redistributed |
| SQL Server (container) | 2022-CU27 | Developer edition: free for development and test, **not for production** (Microsoft EULA) |
| RabbitMQ (container) | 4.3.7 | MPL-2.0 |
| Qdrant (container) | v1.20.0 | Apache-2.0 |
| Ollama (container) | 0.40.14 | MIT |
| nginx-unprivileged (container) | 1.30 | BSD-2-Clause (non-root nginx build) |
| .NET SDK / ASP.NET runtime images | 10.0 | MIT |
| Docker Desktop | – | Free for personal use and small businesses (not installed on the dev machine yet) |
| Gemini API | free tier | Free; Google may use free-tier prompts to improve its products, so public documents only |
