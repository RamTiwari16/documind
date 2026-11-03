# ADR-001: Modular monolith for .NET, plus a separate Python AI service

- Status: Accepted
- Date: 2026-11-03
- Milestone: M0

## Context

DocuMind is a permission-aware document Q&A (RAG) system built by one developer. It needs a security-critical permission
model (who may read which folder) and an AI pipeline (PDF extraction, embeddings, vector search, LLM calls). The two
halves have different runtimes (.NET and Python), different scaling profiles (CRUD and auth versus CPU/GPU and
network-bound LLM work) and different release cadence.

## Decision

1. The .NET side is a **modular monolith with Clean Architecture** (`Api → Application → Domain`,
   `Infrastructure → Application`). Modules (Identity, Folders, Documents, Chat, Memory, Audit) are separated by folders,
   namespaces and EF Core configurations, and talk to each other only through Application interfaces. It is **not** split
   into microservices.
2. The **AI service is a separate Python (FastAPI) process**, plus an ingestion worker that runs from the same image.
3. **RabbitMQ is used only for document ingestion events** (slow, retryable work): `document.uploaded`,
   `document.ingested`, `document.failed`, `document.deleted`. Chat uses plain HTTP + SSE.

## Consequences

- One database and one transaction scope for permissions, documents and audit: strong consistency where it matters,
  no distributed transactions.
- Simple local development and deployment: one .NET process, one Python image, three infrastructure containers.
- Module boundaries are enforced by architecture tests (NetArchTest), so the monolith can be split later if a module
  ever needs independent scaling.
- The Python service can use Python-only libraries (sentence-transformers, Presidio, Gemini SDK) without .NET interop.
- Cost: two runtimes to build, test and secure. The seam between them is a small, versioned contract
  (spec section 4.5) guarded by an internal API key and a short-lived context token.

## Alternatives considered

- **Microservices on the .NET side:** rejected. One developer, normal scale, and a permission model that needs strong
  consistency make the operational cost higher than the benefit.
- **Everything in Python or everything in .NET:** rejected. The portfolio goal is to show a real .NET backend with an
  AI service, and the best RAG tooling (embeddings, PII, LLM SDKs) is in Python.
- **RabbitMQ for chat as well:** rejected. Chat is interactive and streamed; a queue adds latency and complexity
  with no retry benefit.
