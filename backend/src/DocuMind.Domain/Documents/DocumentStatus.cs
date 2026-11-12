namespace DocuMind.Domain.Documents;

/// <summary>
/// Where a document is in ingestion (ADR-007). Pending: stored, its message not yet published. Processing: the message was
/// published and the worker has it. Ready: chunks are searchable. Failed: the worker gave up, or nothing answered in time.
/// </summary>
public enum DocumentStatus
{
    Pending,
    Processing,
    Ready,
    Failed,
}
