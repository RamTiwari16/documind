# Build context: ./ai-service. The same image runs the API (uvicorn) and the ingestion worker.
FROM python:3.15-slim AS build
COPY --from=ghcr.io/astral-sh/uv:0.13.7 /uv /usr/local/bin/uv
ENV UV_COMPILE_BYTECODE=1 UV_LINK_MODE=copy UV_PYTHON_DOWNLOADS=never
WORKDIR /app

# Dependencies first, so this layer is cached until pyproject.toml or uv.lock change.
COPY pyproject.toml uv.lock .python-version ./
# The `embeddings` extra (sentence-transformers + torch from the CPU wheel index, see pyproject.toml) is only needed by the
# worker, but one image serves both containers.
RUN uv sync --frozen --no-dev --no-install-project --extra embeddings

COPY app ./app

FROM python:3.15-slim AS runtime
RUN useradd --system --create-home --uid 10001 app \
    && mkdir -p /models \
    && chown app:app /models
WORKDIR /app
COPY --from=build --chown=app:app /app /app

ENV PATH="/app/.venv/bin:$PATH" \
    PYTHONUNBUFFERED=1 \
    PYTHONDONTWRITEBYTECODE=1 \
    HF_HOME=/models
USER app
EXPOSE 8000
CMD ["uvicorn", "app.main:create_app_from_env", "--factory", "--host", "0.0.0.0", "--port", "8000"]
