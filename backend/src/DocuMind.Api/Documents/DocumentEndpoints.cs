using DocuMind.Api.Http;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Documents;
using DocuMind.Domain.Common;
using DocuMind.Domain.Documents;
using DocuMind.Infrastructure.Documents;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Documents;

/// <summary>The document endpoints of spec 4.7. Folder access is the M1 rule: 404 for what you cannot read, 403 for read-only.</summary>
internal sealed class DocumentEndpoints : IEndpointModule
{
    /// <summary>Multipart framing (boundaries, part headers, the other form fields) on top of the largest file.</summary>
    private const long MultipartOverheadBytes = 1024 * 1024;

    private static readonly Error UnreadableForm =
        Error.Validation("Document.UploadUnreadable", "The upload could not be read. Send one PDF file in a multipart/form-data request.");

    private static readonly Error ExactlyOneFile =
        Error.Validation("Document.OneFileRequired", "Send exactly one PDF file in a multipart/form-data request.");

    public void Map(IEndpointRouteBuilder app)
    {
        var uploadLimit = app.ServiceProvider.GetRequiredService<IOptions<DocumentOptions>>().Value.MaxUploadBytes + MultipartOverheadBytes;

        var inFolder = app.MapGroup("/api/folders/{id:guid}/documents");

        // Filters run in the order they are added: the cheap per-user limit first, then folder access (a database read).
        inFolder.MapPost("/", UploadAsync)
            .AddEndpointFilter<UploadRateLimitFilter>()
            .RequireFolderAccess(Policies.CanWriteFolder)
            .WithMetadata(new RequestSizeLimitMetadata(uploadLimit))
            .DisableAntiforgery() // a JWT in the Authorization header, not a cookie: nothing for a forged form post to ride on
            .WithName("UploadDocument");

        inFolder.MapGet("/", ListAsync)
            .RequireFolderAccess(Policies.CanReadFolder)
            .WithName("ListFolderDocuments");

        var documents = app.MapGroup("/api/documents/{id:guid}");

        documents.MapGet("/", GetAsync)
            .RequireFolderAccess(Policies.CanReadFolder, FolderOfDocumentAsync, DocumentErrors.NotFound)
            .WithName("GetDocument");

        documents.MapDelete("/", DeleteAsync)
            .RequireFolderAccess(Policies.CanWriteFolder, FolderOfDocumentAsync, DocumentErrors.NotFound)
            .WithName("DeleteDocument");

        documents.MapPost("/reprocess", ReprocessAsync)
            .RequireFolderAccess(Policies.CanWriteFolder, FolderOfDocumentAsync, DocumentErrors.NotFound)
            .WithName("ReprocessDocument");
    }

    private static async Task<IResult> UploadAsync(
        Guid id,
        HttpRequest request,
        ICommandHandler<UploadDocumentCommand, DocumentSummary> handler,
        IDocumentSettings settings,
        CancellationToken cancellationToken)
    {
        var maxUploadBytes = settings.MaxUploadBytes;
        if (!request.HasFormContentType)
        {
            return ExactlyOneFile.ToProblem();
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            return UnreadableUpload(exception, maxUploadBytes);
        }

        if (form.Files.Count != 1)
        {
            return ExactlyOneFile.ToProblem();
        }

        var file = form.Files[0];
        await using var content = file.OpenReadStream();
        var result = await handler.Handle(new UploadDocumentCommand(id, file.FileName, content), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Created($"/api/documents/{result.Value.Id}", result.Value);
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

    private static async Task<IResult> ListAsync(
        Guid id,
        IQueryHandler<ListFolderDocumentsQuery, PagedResult<DocumentSummary>> handler,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = Paging.DefaultPageSize)
    {
        var result = await handler.Handle(new ListFolderDocumentsQuery(id, page, pageSize), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }

    private static async Task<IResult> GetAsync(
        Guid id, IQueryHandler<GetDocumentQuery, DocumentSummary> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetDocumentQuery(id), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(result.Value);
    }

    private static async Task<IResult> DeleteAsync(
        Guid id, ICommandHandler<DeleteDocumentCommand> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new DeleteDocumentCommand(id), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.NoContent();
    }

    private static async Task<IResult> ReprocessAsync(
        Guid id, ICommandHandler<ReprocessDocumentCommand> handler, CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ReprocessDocumentCommand(id), cancellationToken);
        return result.IsFailure ? result.Error.ToProblem() : Results.Accepted();
    }

    /// <summary>The folder whose rules apply to a document route; null (and so a 404) for an id that is not a document.</summary>
    private static async ValueTask<Guid?> FolderOfDocumentAsync(HttpContext http) =>
        Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var documentId)
            ? await http.RequestServices.GetRequiredService<IDocumentFolderLookup>().FolderOfAsync(documentId, http.RequestAborted)
            : null;

    private sealed class RequestSizeLimitMetadata(long maxBytes) : IRequestSizeLimitMetadata
    {
        public long? MaxRequestBodySize { get; } = maxBytes;
    }
}
