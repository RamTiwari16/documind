# ADR-007: Ingestion over RabbitMQ: outbox, our own attempt counter, status semantics

- Status: Accepted
- Date: 2026-11-12
- Milestone: M2

## Context

Spec 4.5 puts document ingestion on RabbitMQ (`document.uploaded`, `document.ingested`, `document.failed`, `document.deleted`), with a
dead-letter queue per queue and at most three delivery attempts. Ingestion is slow, can fail for reasons a retry fixes (the vector
store is restarting) and for reasons it cannot (an encrypted PDF), and the API and the worker share no database. Three things have
to hold: a committed upload is never lost, a message delivered twice does no harm, and a document never stays "Processing" forever.

## Decision

1. **Outbox.** An upload, a delete and a reprocess write an `OutboxMessages` row in the same transaction as the change (ADR-006: one
   `SaveChangesAsync`). A hosted dispatcher publishes the oldest unprocessed rows with publisher confirms and `mandatory: true`, so a
   message that no queue accepts is returned by the broker and reported as a failure instead of vanishing. Delivery is **at least
   once**: a crash between publishing and marking the row sends it again, which is safe because the worker is idempotent (item 4).
   Messages for one document must keep their order (an upload must not overtake the delete that follows it), so the first message that
   fails, or is still backing off, **stops the batch**; the backoff doubles from 2 s to 5 minutes (`NextAttemptAt`, an extra column
   beyond the spec 4.6 list).
2. **Topology.** Topic exchange `documind.events`. Queue `documind.ingestion` (keys `document.uploaded`, `document.deleted`) is read by
   the worker, queue `documind.api.status` (keys `document.ingested`, `document.failed`) by the API. Every queue is a **quorum queue**
   with dead-letter exchange `documind.events.dlx` and a `<queue>.dlq` bound by the queue's own name. Messages are persistent JSON
   (camelCase) with the correlation id in the `correlation-id` header. Both the API and the worker declare the same names and
   arguments, so whichever starts first creates them; if the two ever disagree the broker refuses the declaration loudly.
3. **Contract extension.** `document.uploaded` also carries `fileName`: the Qdrant payload (spec 4.5) includes it and the worker has no
   database. Unknown fields are ignored on both sides, so either can add fields without breaking the other.
4. **The worker is idempotent.** A Qdrant point id is a UUIDv5 of `{documentId}:{chunkNo}` under a fixed namespace, so a redelivered or
   reprocessed message overwrites the same points; a re-run that yields fewer chunks deletes the points above the new count; a
   delete removes everything for the document. The worker also verifies the SHA-256 in the message against the file it reads and
   refuses a `storagePath` that is not a plain relative path inside the read-only root.
5. **Attempts are counted in our own header, not by the broker.** Verified in the RabbitMQ 4.3 quorum-queue documentation (the
   pinned version is 4.3.7): since 4.3 a `basic.nack` requeue increments `acquired-count` but **not** `delivery-count`; only
   `basic.reject` and a client crash do. A worker that read `x-delivery-count` to learn "this is attempt 3" would therefore never see
   it move. So a retry **republishes** the message with `x-attempt` one higher and only then acknowledges the original (a crash in
   between leaves two copies: harmless). `x-delivery-limit = 3` stays on the queues only as a backstop against crash loops, which do
   count. The same policy runs on both sides:
   - a message that cannot be read goes straight to the dead-letter queue;
   - a **permanent** failure (hash mismatch, encrypted or unreadable PDF, no text, too many pages or too much text) is reported
     (`document.failed`) and dead-lettered at once, because running it again cannot succeed;
   - a **transient** failure (and any unexpected exception) is retried after 2 s, then 4 s; the third failed attempt is reported and
     dead-lettered; if the report itself cannot be sent, the message is retried so the report is not lost.
6. **Document status.** Pending (stored, its message not yet published) -> Processing (the outbox row was published) -> Ready or
   Failed. `ingested` applies whatever the status (success is the truth about the index; it also repairs a document the sweeper had
   failed), `failed` applies only while Pending or Processing (so a late failure from an older run cannot overwrite a newer success),
   and an event for a document that no longer exists is acknowledged and ignored. Reprocess is allowed from Ready or Failed (409
   otherwise); the chunk count and flag keep describing what is searchable until the new result replaces them.
7. **Stuck documents.** A poison message that keeps killing the worker ends in the dead-letter queue *without* a `document.failed`, a
   lost message never answers, and a worker can be down for hours. A hosted sweeper fails every document that has been Pending or
   Processing for longer than `Documents:StuckAfter` (30 minutes) as `Ingestion.TimedOut`; a person can then Reprocess. A late
   success still turns the document Ready.
8. **Status events** are applied by `IngestionResultService` (not a user command: nobody is signed in, so it is not behind the access
   guard and its audit rows have no user). Concurrent writers to one document (the worker's result and a person's reprocess) meet at
   a `rowversion`: the loser fails visibly (the API answers 409, the status consumer retries).
9. **Errors carry codes, never text.** The worker's `document.failed` holds a stable code and a fixed sentence per code
   (`Pdf.Encrypted`, `Pdf.NoText`, ...), never text from the document or an exception message. Logs name documents by id only.

## Consequences

- No distributed transaction and no lost upload; the price is duplicates, which idempotence absorbs, and a few seconds of latency.
- **Not verified here (no Docker):** that aio-pika and RabbitMQ.Client declare the queue arguments with types the broker treats as
  equivalent (the numeric `x-delivery-limit` is the one to watch), that a reject routes to the `.dlq`, and the mandatory-publish return.
  The broker tests (`RabbitMqBrokerTests`, `DocumentBrokerRoundTripTests`; Python `integration` marker) cover them and CI requires
  them to run; until they have run once on a real broker this ADR's broker behaviour is unproven.
- Two workers can process an upload and the delete that follows it concurrently, and the upload's points could be written after the
  delete removed them. M3's retrieval must therefore confirm that a cited document still exists and is Ready (a cheap join) instead of
  trusting Qdrant alone. Recorded as a follow-up in `PROGRESS.md`.
- A sustained broker outage stops all dispatching (head-of-line); that is the same outage that blocks every publish anyway. The dispatcher
  job logs every failed publish (the exception type only), so an outage or `RabbitMq:Enabled=false` with background jobs on is not silent.
- **Review round 1 (found and fixed):**
  - aio-pika drops a returned (unroutable) `mandatory` message silently unless the channel is opened with `on_return_raises=True` (its default
    is `False`; the lower-level aiormq defaults to `True`). The worker now opens its channel that way and a unit test pins it; the
    integration test expects `DeliveryError`. The earlier text of this ADR ("fails loudly") was true only on the .NET side.
  - The dispatcher marks a document Processing in the same save as the outbox row, which changes the document's `rowversion`: a user's
    delete or reprocess racing it got a spurious 409, and the delete never happened. Delete and Reprocess now start again from the database
    (up to 3 attempts, like logout), and when the dispatcher itself loses that race it records the message as published on its own instead of
    sending it a second time (a duplicate upload after the delete would leave chunks of a deleted document behind).
  - Published outbox rows are purged after `Documents:OutboxRetention` (7 days): the upload message holds the original file name, which the
    audit trail deliberately never keeps.
- **Single dispatcher assumption.** The ordering guarantee (an upload never overtakes the delete that follows it) holds with ONE dispatcher.
  With two API instances publishing at once the sequence upload#1, upload#2 (read by both), delete#1 can re-publish the upload after the
  delete. M3's "cited document exists and is Ready" join covers the effect; a `UPDLOCK, READPAST` claim is the fix when the API is scaled out.
- **One shared broker identity (accepted for M2, for the M7 threat model).** The API and the worker log in with the same broker user, which
  is an administrator of the broker, and **the worker, which parses hostile files, holds it** (so does the API, which holds much more). Anyone holding it can publish `document.ingested`/`document.failed` for any document id, or replay a
  `document.uploaded` with a different `folderId`. Only 127.0.0.1 is published, and the credentials live in the `.env` files, but a
  compromised worker (it parses hostile PDFs) would own the broker. The fix is per-service broker users from a definitions file (API: write
  `document.uploaded|deleted`, read `documind.api.status`; worker: the reverse; neither administers), and for stronger assurance signing the
  upload message so a worker cannot forge it. Not done in M2: it needs the broker's definitions file with hashed passwords and a Docker run to verify.
- **Consuming the status queue:** if republishing a retry fails, the event is dead-lettered rather than requeued. Requeueing would loop for
  ever (RabbitMQ 4.3 does not count requeues, see above) and block every later status event behind it; the stuck-document sweeper fails the
  document instead and a person can reprocess. Chosen on purpose; revisit if it shows up in practice.
- **Deleting is retried for about 6 seconds** (2 s, then 4 s) before the message is dead-lettered; a Qdrant outage longer than that leaves a
  deleted document's chunks behind. Same cover: M3 joins against the database. A reconciliation job (Qdrant against the database) is the proper fix.
