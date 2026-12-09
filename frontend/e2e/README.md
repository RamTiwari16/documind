# End-to-end tests

Playwright drives a real browser against a running stack. There are seven specs:

| Spec | What it proves | Needs |
|---|---|---|
| `auth-and-access.spec.ts` | Sign-in, `returnUrl`, session restore from the refresh cookie, sign-out, the token kept out of storage, what a Viewer / Manager / Admin can reach, and that the **API** answers 403 to a Viewer | the API + the app (no Docker) |
| `happy-path.spec.ts` | Upload with live status, delete, a streamed answer with sources, Stop, a blocked answer being discarded, a refused question coming back into the box, hostile model output rendered safely in a real browser | the API + the app; **full stack** for "becomes Ready"; a model key for the real answer |
| `settings.spec.ts` | The Settings page (M5): what the assistant remembers and knows about the person; deleting a memory; a hostile memory text shown as text | the API + the app (memories are answered with `page.route`) |
| `tools.spec.ts` | The tool status line while an answer streams and the tool calls in the Admin audit log (M6). First run on 2026-12-09 against the compose stack: 5 of 5 pass (4 had failed on test-helper bugs, fixed) | the API + the app |
| `theme-and-tabs.spec.ts` | The palettes, the day and night toggle and reduced motion (ADR-016) | the app |
| `admin-look.spec.ts` | The look of the Users page: cards, role pills, entrances, phone width (ADR-016) | the API + the app |
| `screens-look.spec.ts` | Folders, a folder's documents, Permissions and Audit line up with each other and fit a phone (ADR-016) | the API + the app |

The chat answer in `happy-path.spec.ts` is a **scripted event stream** (the chat is created through the real API, only the answer is
scripted), so the client path (stream parsing, citations, Stop, rendering) is tested deterministically without a model. The test that
asks a real model is skipped unless `E2E_STACK=full` and `E2E_REAL_LLM=1` are both set.

## Credentials

Never in a file. The specs read `E2E_ADMIN_PASSWORD`, `E2E_MANAGER_PASSWORD` and `E2E_VIEWER_PASSWORD` (the same values the API was started
with as `Seed__AdminPassword` and so on). The emails default to `admin@`, `manager@`, `viewer@documind.local`; override with
`E2E_ADMIN_EMAIL` etc. The API limits sign-ins to 10 a minute per address; `signIn` waits out a 429 and tries again.

## Without Docker (what was done on the development machine)

```bash
# 1. the API on LocalDB, with throw-away values for the secrets (nothing here is written to a file in git)
export Jwt__SigningKey=$(python -c "import secrets; print(secrets.token_hex(32))")
export AiService__InternalApiKey=$(python -c "import secrets; print(secrets.token_hex(32))")
export Tools__ContextTokenKey=$(python -c "import secrets; print(secrets.token_hex(32))")   # since M6 the API refuses to start without it
export Seed__AdminPassword=Aa1-$(python -c "import secrets; print(secrets.token_hex(12))")   # likewise Manager and Viewer
export ConnectionStrings__Default='Server=(localdb)\MSSQLLocalDB;Database=DocuMindE2E;Trusted_Connection=True;TrustServerCertificate=True'
export Database__MigrateOnStartup=true RabbitMq__Enabled=false Documents__BackgroundJobs=false
export OpenApi__Enabled=true      # optional: the OpenAPI document and the Scalar UI (also set by launchSettings.json for `dotnet run`)
export ASPNETCORE_URLS=http://localhost:5080 ASPNETCORE_ENVIRONMENT=Development
dotnet run --project backend/src/DocuMind.Api

# 2. the app (the dev server proxies /api to :5080)
cd frontend && npm start            # http://localhost:4200

# 3. the tests
export E2E_ADMIN_PASSWORD=$Seed__AdminPassword E2E_MANAGER_PASSWORD=$Seed__ManagerPassword E2E_VIEWER_PASSWORD=$Seed__ViewerPassword
npx playwright install chromium      # once
npx playwright test
```

If port 4200 is taken, start `ng serve --port 4300` and set `E2E_BASE_URL=http://localhost:4300`.
With `RabbitMq__Enabled=false` an uploaded document stays "Waiting to be processed": that is what the spec expects without `E2E_STACK=full`.

## With Docker (CI)

`docker compose up -d`, then `E2E_STACK=full E2E_BASE_URL=http://localhost:4200 npx playwright test` with the passwords from `.env`
(`SEED_*_PASSWORD`). The `docker` job in `.github/workflows/ci.yml` does this, passes **only** those three passwords to the test process, runs with
traces off (a trace records the typed password and the access token) and uploads the HTML report when it fails. The sign-in helper puts the
password in with `evaluate` (Playwright titles a `fill` step with the value, and the HTML report keeps step titles), clears the field whatever happens
(a failure snapshot is in the report), and `::add-mask::` keeps the three values out of the log. Do not `fill()` a secret in a test.
