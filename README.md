# DocuMind

> Work in progress: the full README (architecture diagram, component map, screenshots) is a milestone M7 deliverable.
> See [PROGRESS.md](PROGRESS.md) for status and [docs/spec.md](docs/spec.md) for the full specification.

**Problem:** organisations keep PDFs in folders with different access rules, and people cannot quickly ask questions across
the ones they are allowed to read.
**Solution:** DocuMind answers questions from the user's permitted folders only, streams the answer, and cites file and page.
**Safety:** permission filtering happens on the server, before any text reaches the LLM.

## Public data only

DocuMind uses the **Gemini API free tier** (with Ollama as a local fallback). Google may use free-tier prompts to improve
its products, so use **public documents only** (for example RBI circulars, government PDFs). Never upload company, client
or personal data.

## Run it

```bash
cp .env.example .env                        # secrets are EMPTY on purpose: fill in every one
cp ai-service/.env.example ai-service/.env  # add your Gemini key here, and only here
# generate a strong secret (64 hex chars) for each one:
uv run python -c "import secrets; print(secrets.token_hex(32))"
# MSSQL_SA_PASSWORD and MSSQL_APP_PASSWORD must mix upper, lower, digit and symbol, so use 'Aa1!' + 24 hex chars:
uv run python -c "import secrets; print('Aa1!' + secrets.token_hex(12))"
# JWT_SIGNING_KEY: 64 hex chars (above). SEED_*_PASSWORD (demo users): 12+ chars with upper, lower and digit:
uv run python -c "import secrets; print('Aa1-' + secrets.token_hex(12))"
docker compose up -d --build
docker compose --profile local-llm up -d --build   # also start Ollama
# app: http://localhost:4200   API: http://localhost:5080
# demo users: admin@documind.local, manager@documind.local, viewer@documind.local (passwords = the SEED_*_PASSWORD values)
```

The cookie endpoints check the browser's origin against the address you browse, so `http://localhost:4200` and `http://127.0.0.1:4200` both work.

### Deploying behind HTTPS (operational requirements)

The stack serves plain HTTP on the loopback interface and carries no certificates ([ADR-004](docs/adr/004-tls-cookies-and-api-security-headers.md)).
For anything beyond a developer machine:

- **Terminate TLS in front of nginx** (reverse proxy, load balancer or ingress). Without it, tokens travel in clear text.
- **Tell nginx who the proxy is** (`set_real_ip_from`, `real_ip_header X-Forwarded-For`, see the commented block in
  `frontend/nginx.conf`). The login and refresh rate limits are per client address; without this every client looks like the
  proxy, so one abuser could lock everybody out of signing in.
- Set the real hostname: `AllowedHosts` (the hosts the API answers to) and `Cors__AllowedOrigins__0` (your `https://` origin).
  Both fail closed: with the defaults the API answers 400 to an unknown host and the cookie endpoints answer 403 to a foreign origin.
- Replace the demo users, or at least their passwords, and never reuse the `.env` secrets elsewhere.
- Optional: `Auth__LoginQueueWait` (default `00:00:10`, allowed `00:00:01` to `00:01:00`) is how long a login attempt waits for its
  turn on one account before it is refused without being counted. Only a flood against a single account gets there (ADR-002).
- The password hasher's iteration count is not a setting (raising it is a code change, ADR-002). After one, each account's hash is upgraded
  on its owner's next login; until an account has signed in, it verifies faster than the new-cost dummy hash, so a request for an
  existing, not-yet-upgraded email can be told apart from an unknown one for a while.

## Run the tests

```bash
cd backend    && dotnet test      # API integration tests need SQL Server: LocalDB (Windows), Docker, or DOCUMIND_TEST_SQLSERVER (ADR-005)
cd ai-service && uv run pytest --cov
cd frontend   && npm test
```

## Licence

[MIT](LICENSE)
