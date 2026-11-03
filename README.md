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
# MSSQL_SA_PASSWORD must mix upper, lower, digit and symbol, so use 'Aa1!' + 24 hex chars:
uv run python -c "import secrets; print('Aa1!' + secrets.token_hex(12))"
docker compose up -d --build
docker compose --profile local-llm up -d --build   # also start Ollama
# app: http://localhost:4200   API: http://localhost:5080
```

## Run the tests

```bash
cd backend    && dotnet test
cd ai-service && uv run pytest --cov
cd frontend   && npm test
```

## Licence

[MIT](LICENSE)
