using DocuMind.Application.Documents;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Documents;

public sealed class DocumentOptions
{
    public const string SectionName = "Documents";

    /// <summary>The largest PDF accepted (spec 7: 20 MB, configurable).</summary>
    public long MaxUploadBytes { get; set; } = 20 * 1024 * 1024;

    /// <summary>Pending or Processing for this long and the document is failed as timed out.</summary>
    public TimeSpan StuckAfter { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Published outbox rows are purged after this long (they hold the original file name of the upload).</summary>
    public TimeSpan OutboxRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>The outbox dispatcher and the stuck-document sweeper. Tests that need a quiet database switch them off.</summary>
    public bool BackgroundJobs { get; set; } = true;

    public TimeSpan DispatchInterval { get; set; } = TimeSpan.FromSeconds(2);

    public int DispatchBatchSize { get; set; } = 20;

    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(1);
}

internal sealed class DocumentOptionsValidator : IValidateOptions<DocumentOptions>
{
    public ValidateOptionsResult Validate(string? name, DocumentOptions options)
    {
        var failures = new List<string>();
        if (options.MaxUploadBytes is < 1024 or > 200L * 1024 * 1024)
        {
            failures.Add("Documents:MaxUploadBytes must be between 1 KB and 200 MB.");
        }

        if (options.StuckAfter < TimeSpan.FromMinutes(1))
        {
            failures.Add("Documents:StuckAfter must be at least one minute (ingestion of a large PDF takes a while).");
        }

        if (options.OutboxRetention < TimeSpan.FromHours(1))
        {
            failures.Add("Documents:OutboxRetention must be at least one hour (a message that is still being retried must survive).");
        }

        if (options.DispatchInterval < TimeSpan.FromMilliseconds(100) || options.SweepInterval < TimeSpan.FromSeconds(1))
        {
            failures.Add("Documents:DispatchInterval must be at least 100 ms and Documents:SweepInterval at least one second.");
        }

        if (options.DispatchBatchSize is < 1 or > 500)
        {
            failures.Add("Documents:DispatchBatchSize must be between 1 and 500.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

internal sealed class DocumentSettings(IOptions<DocumentOptions> options) : IDocumentSettings
{
    public long MaxUploadBytes => options.Value.MaxUploadBytes;

    public TimeSpan StuckAfter => options.Value.StuckAfter;

    public TimeSpan OutboxRetention => options.Value.OutboxRetention;
}

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>
    /// Where uploads live: a shared volume in Docker (<c>/data/files</c>, mounted read-only in the worker). Relative paths are
    /// resolved against the working directory, which is only meant for local development.
    /// </summary>
    public string RootPath { get; set; } = "data/files";
}

internal sealed class StorageOptionsValidator : IValidateOptions<StorageOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageOptions options) =>
        string.IsNullOrWhiteSpace(options.RootPath)
            ? ValidateOptionsResult.Fail("Storage:RootPath must be set.")
            : ValidateOptionsResult.Success;
}
