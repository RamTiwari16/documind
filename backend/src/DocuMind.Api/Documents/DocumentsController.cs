using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Documents;
using DocuMind.Domain.Common;
using DocuMind.Domain.Documents;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Documents;

/// <summary>The document endpoints of spec 4.7. Folder access is the M1 rule: 404 for what you cannot read, 403 for read-only.</summary>
[Route("api")]
public sealed class DocumentsController : ApiControllerBase
{
    private static readonly Error UnreadableForm =
        Error.Validation("Document.UploadUnreadable", "The upload could not be read. Send one PDF file in a multipart/form-data request.");

    private static readonly Error ExactlyOneFile =
        Error.Validation("Document.OneFileRequired", "Send exactly one PDF file in a multipart/form-data request.");

    // Filters run in order: the cheap per-user limit first (Order -1), then folder access (Order 0, a database read).
    // The JWT travels in the Authorization header, not a cookie: nothing for a forged form post to ride on, so no antiforgery token.
    [HttpPost("folders/{id:guid}/documents", Name = "UploadDocument")]
    [ProducesResponseType<DocumentSummary>(StatusCodes.Status201Created)]
    [ServiceFilter(typeof(UploadRateLimitFilter), Order = -1)]
    [RequireFolderAccess(Policies.CanWriteFolder)]
    [UploadSizeLimit]
    [DisableFormValueModelBinding]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> UploadAsync(
        Guid id,
        [FromServices] ICommandHandler<UploadDocumentCommand, DocumentSummary> handler,
        [FromServices] IDocumentSettings settings,
        CancellationToken cancellationToken)
    {
        var maxUploadBytes = settings.MaxUploadBytes;
        if (!Request.HasFormContentType)
        {
            return ExactlyOneFile.ToProblem().AsActionResult();
        }

        IFormCollection form;
        try
        {
            form = await Request.ReadFormAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            return UnreadableUpload(exception, maxUploadBytes).AsActionResult();
        }

        if (form.Files.Count != 1)
        {
            return ExactlyOneFile.ToProblem().AsActionResult();
        }

        var file = form.Files[0];
        await using var content = file.OpenReadStream();
        var result = await handler.Handle(new UploadDocumentCommand(id, file.FileName, content), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Created($"/api/documents/{result.Value.Id}", result.Value);
    }

    /// <summary>
    /// A body that cannot be read as a form: too many fields or part headers, no boundary, truncated, a chunked body over the
    /// cap, a stalled or aborted client. It is the client's fault, so it is answered as one (413, 408 or 400) and not as a
    /// server error with a stack trace in the log.
    /// </summary>
    internal static IResult UnreadableUpload(Exception exception, long maxUploadBytes) =>
        exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }
            ? DocumentErrors.TooLarge(maxUploadBytes).ToProblem()
            : exception is BadHttpRequestException { StatusCode: StatusCodes.Status408RequestTimeout }
                ? ProblemMapping.Problem(StatusCodes.Status408RequestTimeout, "Request timeout", "Document.UploadTimedOut", "The upload took too long to arrive.")
                : UnreadableForm.ToProblem();

    [HttpGet("folders/{id:guid}/documents", Name = "ListFolderDocuments")]
    [ProducesResponseType<PagedResult<DocumentSummary>>(StatusCodes.Status200OK)]
    [RequireFolderAccess(Policies.CanReadFolder)]
    public async Task<IActionResult> ListAsync(
        Guid id,
        [FromServices] IQueryHandler<ListFolderDocumentsQuery, PagedResult<DocumentSummary>> handler,
        CancellationToken cancellationToken,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = Paging.DefaultPageSize)
    {
        var result = await handler.Handle(new ListFolderDocumentsQuery(id, page, pageSize), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpGet("documents/{id:guid}", Name = "GetDocument")]
    [ProducesResponseType<DocumentSummary>(StatusCodes.Status200OK)]
    [RequireDocumentFolderAccess(Policies.CanReadFolder)]
    public async Task<IActionResult> GetAsync(
        Guid id, [FromServices] IQueryHandler<GetDocumentQuery, DocumentSummary> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetDocumentQuery(id), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Ok(result.Value);
    }

    [HttpDelete("documents/{id:guid}", Name = "DeleteDocument")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [RequireDocumentFolderAccess(Policies.CanWriteFolder)]
    public async Task<IActionResult> DeleteAsync(
        Guid id, [FromServices] ICommandHandler<DeleteDocumentCommand> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new DeleteDocumentCommand(id), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : NoContent();
    }

    [HttpPost("documents/{id:guid}/reprocess", Name = "ReprocessDocument")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [RequireDocumentFolderAccess(Policies.CanWriteFolder)]
    public async Task<IActionResult> ReprocessAsync(
        Guid id, [FromServices] ICommandHandler<ReprocessDocumentCommand> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ReprocessDocumentCommand(id), cancellationToken);
        return result.IsFailure ? ProblemFor(result.Error) : Accepted();
    }
}

/// <summary>
/// The folder rules for a route whose {id} is a document, not a folder: the document's folder is looked up. A malformed id or an
/// unknown document is a 404.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireDocumentFolderAccessAttribute(string policy) : FolderAccessFilterAttribute(policy)
{
    protected override Error NotFound => DocumentErrors.NotFound;

    protected override async ValueTask<Guid?> FolderIdAsync(HttpContext http) =>
        Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var documentId)
            ? await http.RequestServices.GetRequiredService<IDocumentFolderLookup>().FolderOfAsync(documentId, http.RequestAborted)
            : null;
}
