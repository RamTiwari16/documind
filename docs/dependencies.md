# Dependencies and licences

Rule (spec section 2.1): free tools only, open-source or free editions, licence checked **before** a dependency is added.
Banned: MediatR v13+, AutoMapper v15+, FluentAssertions v8+, MassTransit v9+ (commercial); PyMuPDF (AGPL); LangChain and
LlamaIndex (avoided on purpose).

Licences below were read from package metadata on 2026-11-03 (M0) and 2026-11-04 (M1) (NuGet nuspec, npm `package.json`, Python distribution
metadata, PyPI for Linux-only packages), not from memory. Only **direct** dependencies are listed for .NET and npm; the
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
| Shouldly | 4.3.0 | BSD-3-Clause | Assertions (FluentAssertions v8+ is commercial) |
| NetArchTest.Rules | 1.3.2 | MIT (per GitHub repo; the nuspec has no licence field) | Architecture tests. Last upstream push 2024-07; watch for abandonment |
| Microsoft.AspNetCore.Mvc.Testing | 10.0.14 | MIT | `WebApplicationFactory` integration tests |

## Python (`ai-service/uv.lock`)

Direct: fastapi, uvicorn[standard], pydantic-settings (runtime); pytest, pytest-asyncio, pytest-cov, httpx, ruff, mypy (dev).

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

Follow-up: Starlette warns that `TestClient` with `httpx` is deprecated in favour of `httpx2`. Check the `httpx2` licence
before switching (tests only, no runtime impact today).

## npm (`frontend/package.json`)

| Package | Version | Licence |
|---|---|---|
| @angular/* (common, compiler, core, forms, platform-browser, router, build, cli, compiler-cli) | 22.2.x | MIT |
| rxjs | 7.8.2 | Apache-2.0 |
| tslib | 2.9.1 | 0BSD |
| typescript | 6.0.3 | Apache-2.0 |
| vitest / jsdom | 5.1.0 / 30.1.3 | MIT |
| eslint / @eslint/js | 10.14.0 / 10.0.1 | MIT |
| angular-eslint / typescript-eslint | 22.6.0 / 8.71.0 | MIT |
| eslint-plugin-boundaries | 7.4.1 | MIT |
| prettier | 3.9.10 | MIT |

## Tools and container images

| Item | Version | Licence / terms |
|---|---|---|
| uv | 0.13.7 | MIT OR Apache-2.0 |
| dotnet-ef (local tool, `backend/.config/dotnet-tools.json`) | 10.0.14 | MIT |
| gitleaks (CI secret scan, official container image `zricethezav/gitleaks`) | v8.30.1 | MIT (the GitHub Action wrapper is not OSI-licensed, so it is not used) |
| pip-audit (CI, via `uvx`) | latest | Apache-2.0 |
| sqlcmd / mssql-tools18 (inside the SQL Server image, for `sqlserver-init`) | 18 | Microsoft EULA, container use only, not redistributed |
| SQL Server (container) | 2022-CU27 | Developer edition: free for development and test, **not for production** (Microsoft EULA) |
| RabbitMQ (container) | 4.3.7 | MPL-2.0 |
| Qdrant (container) | v1.20.0 | Apache-2.0 |
| Ollama (container) | 0.40.14 | MIT |
| nginx-unprivileged (container) | 1.30 | BSD-2-Clause (non-root nginx build) |
| .NET SDK / ASP.NET runtime images | 10.0 | MIT |
| Docker Desktop | – | Free for personal use and small businesses (not installed on the dev machine yet) |
| Gemini API | free tier | Free; Google may use free-tier prompts to improve its products, so public documents only |
