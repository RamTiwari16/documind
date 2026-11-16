using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Documents;
using DocuMind.Domain.Documents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;

namespace DocuMind.Api.IntegrationTests;

public sealed class SmallUploadApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?> { ["Documents:MaxUploadBytes"] = "2048" };
}

public sealed class LowUploadRateApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?> { ["RateLimiting:UploadPerMinute"] = "2" };
}

/// <summary>The real API, the real file system and SQL Server, with the outbox dispatcher running against a publisher that records.</summary>
public sealed class DispatchingApiFactory : ApiFactory
{
    public RecordingMessagePublisher Publisher { get; } = new();

    public CollectingSink Sink { get; } = new();

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Documents:BackgroundJobs"] = "true",
        ["Documents:DispatchInterval"] = "00:00:00.200",
    };

    protected override void ConfigureExtraServices(IServiceCollection services)
    {
        services.RemoveAll<IMessagePublisher>();
        services.AddSingleton<IMessagePublisher>(Publisher);
        services.AddSingleton<ILogEventSink>(Sink);
    }
}

public sealed class RecordingMessagePublisher : IMessagePublisher
{
    private readonly List<(string RoutingKey, string Payload, string? CorrelationId)> _published = [];

    /// <summary>The number of upcoming calls that fail, as a broker that is down would.</summary>
    public int FailNext { get; set; }

    public IReadOnlyList<(string RoutingKey, string Payload, string? CorrelationId)> Published
    {
        get
        {
            lock (_published)
            {
                return [.. _published];
            }
        }
    }

    public Task PublishAsync(string routingKey, string payloadJson, string? correlationId, CancellationToken cancellationToken)
    {
        lock (_published)
        {
            if (FailNext > 0)
            {
                FailNext--;
                throw new IOException("broker unreachable");
            }

            _published.Add((routingKey, payloadJson, correlationId));
        }

        return Task.CompletedTask;
    }
}

/// <summary>A1 to A7, A13, A14: the document endpoints end to end.</summary>
public class DocumentEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<T> InDb<T>(Func<IAppDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<IAppDbContext>());
    }

    private string StoredFile(string storagePath) => Path.Combine(factory.StorageRoot, storagePath);

    // --- upload ----------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task A_manager_with_write_access_uploads_a_pdf_and_everything_lands_together()
    {
        var content = PdfUploads.Pdf(4096);

        var response = await PdfUploads.UploadAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "Leave policy.pdf", content);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await JsonOf(response);
        var id = body.GetProperty("id").GetGuid();
        response.Headers.Location!.ToString().ShouldBe($"/api/documents/{id}");
        body.GetProperty("fileName").GetString().ShouldBe("Leave policy.pdf");
        body.GetProperty("status").GetString().ShouldBe("Pending");
        body.GetProperty("sizeBytes").GetInt64().ShouldBe(4096);
        body.TryGetProperty("injectionFlagged", out _).ShouldBeFalse(); // not for a Manager
        body.TryGetProperty("errorCode", out _).ShouldBeFalse();

        var document = await InDb(db => db.Documents.SingleAsync(d => d.Id == id));
        (await File.ReadAllBytesAsync(StoredFile(document.StoragePath))).ShouldBe(content);
        document.StoragePath.ShouldStartWith(_world.CircularsId.ToString("N") + "/");
        document.UploadedBy.ShouldBe(_world.Manager.User.Id);

        var message = await InDb(db => db.OutboxMessages.SingleAsync(m => m.PayloadJson.Contains(id.ToString())));
        message.Type.ShouldBe("document.uploaded");
        message.ProcessedAt.ShouldBeNull(); // no broker in this host: the message waits in the outbox
        var payload = JsonDocument.Parse(message.PayloadJson).RootElement;
        payload.GetProperty("storagePath").GetString().ShouldBe(document.StoragePath);
        payload.GetProperty("contentHash").GetString().ShouldBe(document.ContentHash);
        payload.GetProperty("fileName").GetString().ShouldBe("Leave policy.pdf");
        payload.GetProperty("correlationId").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [SqlServerFact]
    public async Task A_pdf_far_bigger_than_an_ordinary_request_body_is_accepted_up_to_the_configured_cap()
    {
        // Every other /api request is capped at 64 KB (RequestBodyLimitMiddleware); the upload declares its own, larger limit.
        var content = PdfUploads.Pdf(2 * 1024 * 1024);

        var response = await PdfUploads.UploadAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "two-megabytes.pdf", content);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var id = (await JsonOf(response)).GetProperty("id").GetGuid();
        var stored = await InDb(db => db.Documents.SingleAsync(d => d.Id == id));
        new FileInfo(StoredFile(stored.StoragePath)).Length.ShouldBe(content.Length);
    }

    [SqlServerFact]
    public async Task The_upload_is_audited_without_the_file_name()
    {
        var document = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "Aadhaar 1234 5678 9012 - Ram Kumar.pdf");

        var entry = await InDb(db => db.AuditLogs.SingleAsync(a => a.Action == "document.uploaded" && a.ResourceId == document.Id.ToString()));

        entry.UserId.ShouldBe(_world.Manager.User.Id);
        entry.Details.ShouldNotBeNull();
        entry.Details.ShouldNotContain("Aadhaar");
        entry.Details.ShouldNotContain("Ram");
        entry.CorrelationId.ShouldNotBeNullOrWhiteSpace();
    }

    [SqlServerFact]
    public async Task A_hostile_file_name_is_only_a_label_and_never_a_path()
    {
        var document = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "../../../etc/passwd‮gpj.pdf");

        document.FileName.ShouldBe("passwdgpj.pdf");
        var stored = await InDb(db => db.Documents.SingleAsync(d => d.Id == document.Id));
        stored.StoragePath.ShouldNotContain("passwd");
        Path.GetFullPath(StoredFile(stored.StoragePath)).ShouldStartWith(Path.GetFullPath(factory.StorageRoot));
    }

    [SqlServerFact]
    public async Task A_file_that_is_not_a_pdf_is_refused_even_with_a_pdf_name_and_nothing_is_kept()
    {
        var before = Directory.Exists(factory.StorageRoot) ? Directory.GetFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Length : 0;
        var rowsBefore = await InDb(db => db.Documents.CountAsync());

        var response = await PdfUploads.UploadAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "fake.pdf", "MZ this is an executable"u8.ToArray());

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("code").GetString().ShouldBe("Document.NotPdf");
        (Directory.Exists(factory.StorageRoot) ? Directory.GetFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Length : 0).ShouldBe(before);
        (await InDb(db => db.Documents.CountAsync())).ShouldBe(rowsBefore);
    }

    [SqlServerTheory]
    [InlineData("notes.txt")]
    [InlineData("policy.pdf.exe")]
    [InlineData("policy")]
    public async Task A_real_pdf_with_another_extension_is_refused(string name)
    {
        var response = await PdfUploads.UploadAsync(_world.Client, _world.Manager.Token, _world.CircularsId, name);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("code").GetString().ShouldBe("Document.NotPdf");
    }

    [SqlServerFact]
    public async Task An_empty_file_is_refused()
    {
        var response = await PdfUploads.UploadAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "empty.pdf", []);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerFact]
    public async Task Exactly_one_file_must_be_sent()
    {
        var token = _world.Manager.Token;
        var url = $"/api/folders/{_world.CircularsId}/documents";

        var none = await _world.Client.SendAsync(HttpMethod.Post, url, new MultipartFormDataContent { { new StringContent("x"), "note" } }, token);
        var two = await _world.Client.SendAsync(HttpMethod.Post, url, PdfUploads.Form(("file", "a.pdf", PdfUploads.Pdf()), ("file", "b.pdf", PdfUploads.Pdf())), token);
        var notMultipart = await _world.Client.SendAsync(HttpMethod.Post, url, new { fileName = "a.pdf" }, token);

        foreach (var response in new[] { none, two, notMultipart })
        {
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await JsonOf(response)).GetProperty("code").GetString().ShouldBe("Document.OneFileRequired");
        }
    }

    [SqlServerFact]
    public async Task A_viewer_with_read_access_cannot_upload_and_gets_the_folder_forbidden_answer()
    {
        var response = await PdfUploads.UploadAsync(_world.Client, _world.Viewer.Token, _world.CircularsId);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await JsonOf(response)).GetProperty("code").GetString().ShouldBe("Folder.WriteForbidden");
    }

    [SqlServerFact]
    public async Task A_folder_that_does_not_exist_and_one_the_caller_cannot_read_answer_alike()
    {
        var unknown = await PdfUploads.UploadAsync(_world.Client, _world.Viewer.Token, Guid.NewGuid());
        var hidden = await PdfUploads.UploadAsync(_world.Client, _world.Viewer.Token, _world.PoliciesId);

        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        hidden.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await JsonOf(hidden)).GetProperty("code").GetString().ShouldBe((await JsonOf(unknown)).GetProperty("code").GetString());
    }

    // --- who sees what ---------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Only_the_admin_sees_the_injection_flag_and_only_writers_see_the_error_code()
    {
        var flagged = await PdfUploads.UploadOkAsync(_world.Client, _world.Admin.Token, _world.CircularsId, "flagged.pdf");
        await PdfUploads.MarkIngestedAsync(factory, flagged.Id, 4, "instruction_override");
        var failed = await PdfUploads.UploadOkAsync(_world.Client, _world.Admin.Token, _world.CircularsId, "failed.pdf");
        await PdfUploads.MarkFailedAsync(factory, failed.Id, "Pdf.Encrypted");

        async Task<(JsonElement Flagged, JsonElement Failed)> As(string token) => (
            await JsonOf(await _world.Client.GetAsync($"/api/documents/{flagged.Id}", token)),
            await JsonOf(await _world.Client.GetAsync($"/api/documents/{failed.Id}", token)));

        var admin = await As(_world.Admin.Token);
        admin.Flagged.GetProperty("injectionFlagged").GetBoolean().ShouldBeTrue();
        admin.Flagged.GetProperty("status").GetString().ShouldBe("Ready");
        admin.Flagged.GetProperty("chunkCount").GetInt32().ShouldBe(4);
        admin.Failed.GetProperty("errorCode").GetString().ShouldBe("Pdf.Encrypted");

        var manager = await As(_world.Manager.Token); // can write to Circulars
        manager.Flagged.TryGetProperty("injectionFlagged", out _).ShouldBeFalse();
        manager.Failed.GetProperty("errorCode").GetString().ShouldBe("Pdf.Encrypted");

        var viewer = await As(_world.Viewer.Token); // read-only
        viewer.Flagged.TryGetProperty("injectionFlagged", out _).ShouldBeFalse();
        viewer.Failed.TryGetProperty("errorCode", out _).ShouldBeFalse();
        viewer.Failed.GetProperty("status").GetString().ShouldBe("Failed");
    }

    [SqlServerFact]
    public async Task The_folder_listing_is_newest_first_and_paged_and_a_bad_page_size_is_a_400()
    {
        var first = await PdfUploads.UploadOkAsync(_world.Client, _world.Admin.Token, _world.PoliciesId, "listing-1.pdf");
        await Task.Delay(20);
        var second = await PdfUploads.UploadOkAsync(_world.Client, _world.Admin.Token, _world.PoliciesId, "listing-2.pdf");

        var page = await ApiClient.ReadAsync<PagedResult<DocumentSummary>>(
            await _world.Client.GetAsync($"/api/folders/{_world.PoliciesId}/documents?page=1&pageSize=2", _world.Manager.Token));

        page.Items.Select(d => d.Id).ShouldBe([second.Id, first.Id]);
        page.TotalCount.ShouldBeGreaterThanOrEqualTo(2);
        (await _world.Client.GetAsync($"/api/folders/{_world.PoliciesId}/documents?pageSize=0", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [SqlServerFact]
    public async Task A_document_that_is_missing_and_one_in_a_folder_the_caller_cannot_read_answer_alike()
    {
        var hidden = await PdfUploads.UploadOkAsync(_world.Client, _world.Admin.Token, _world.PoliciesId, "hidden.pdf");

        var unreadable = await _world.Client.GetAsync($"/api/documents/{hidden.Id}", _world.Viewer.Token);
        var missing = await _world.Client.GetAsync($"/api/documents/{Guid.NewGuid()}", _world.Viewer.Token);

        unreadable.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await JsonOf(unreadable)).GetProperty("code").GetString().ShouldBe("Document.NotFound");
        (await JsonOf(missing)).GetProperty("code").GetString().ShouldBe("Document.NotFound");
    }

    // --- delete and reprocess --------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Deleting_removes_the_row_and_the_file_and_leaves_a_delete_message()
    {
        var document = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "to-delete.pdf");
        var path = (await InDb(db => db.Documents.SingleAsync(d => d.Id == document.Id))).StoragePath;

        var response = await _world.Client.SendAsync(HttpMethod.Delete, $"/api/documents/{document.Id}", null, _world.Manager.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        File.Exists(StoredFile(path)).ShouldBeFalse();
        (await InDb(db => db.Documents.AnyAsync(d => d.Id == document.Id))).ShouldBeFalse();
        var message = await InDb(db => db.OutboxMessages.SingleAsync(m => m.Type == "document.deleted" && m.PayloadJson.Contains(document.Id.ToString())));
        message.ProcessedAt.ShouldBeNull();
        (await _world.Client.GetAsync($"/api/documents/{document.Id}", _world.Manager.Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [SqlServerFact]
    public async Task A_failed_document_can_be_reprocessed_once_and_not_twice()
    {
        var document = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "again.pdf");
        await PdfUploads.MarkFailedAsync(factory, document.Id, "Pdf.Unreadable");

        var first = await _world.Client.SendAsync(HttpMethod.Post, $"/api/documents/{document.Id}/reprocess", null, _world.Manager.Token);
        var second = await _world.Client.SendAsync(HttpMethod.Post, $"/api/documents/{document.Id}/reprocess", null, _world.Manager.Token);

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await JsonOf(second)).GetProperty("code").GetString().ShouldBe("Document.AlreadyProcessing");
        var now = await InDb(db => db.Documents.SingleAsync(d => d.Id == document.Id));
        now.Status.ShouldBe(DocumentStatus.Pending);
        now.ErrorCode.ShouldBeNull();
        (await InDb(db => db.OutboxMessages.CountAsync(m => m.Type == "document.uploaded" && m.PayloadJson.Contains(document.Id.ToString())))).ShouldBe(2);
    }

    // --- bodies that cannot be read as a form are the client's fault (independent review of M2) -----------------------------

    private async Task<HttpResponseMessage> PostRawAsync(string contentType, byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        return await _world.Client.SendAsync(HttpMethod.Post, $"/api/folders/{_world.CircularsId}/documents", content, _world.Manager.Token);
    }

    private static byte[] Ascii(string text) => System.Text.Encoding.ASCII.GetBytes(text);

    [SqlServerFact]
    public async Task A_multipart_body_without_a_boundary_is_a_bad_request_not_a_server_error()
    {
        var response = await PostRawAsync("multipart/form-data", Ascii("--x\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.pdf\"\r\n\r\n%PDF-1.7\r\n--x--\r\n"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("code").GetString().ShouldBe("Document.UploadUnreadable");
    }

    [SqlServerFact]
    public async Task A_truncated_multipart_body_is_a_bad_request_not_a_server_error()
    {
        var response = await PostRawAsync(
            "multipart/form-data; boundary=x",
            Ascii("--x\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.pdf\"\r\n\r\n%PDF-1.7 and then the body just stops"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("code").GetString().ShouldBe("Document.UploadUnreadable");
    }

    [SqlServerFact]
    public async Task A_form_with_far_too_many_fields_is_a_bad_request_not_a_server_error()
    {
        var body = new System.Text.StringBuilder();
        for (var i = 0; i < 1500; i++)
        {
            body.Append("--x\r\nContent-Disposition: form-data; name=\"f").Append(i).Append("\"\r\n\r\nv\r\n");
        }

        body.Append("--x--\r\n");

        var response = await PostRawAsync("multipart/form-data; boundary=x", Ascii(body.ToString()));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("code").GetString().ShouldBe("Document.UploadUnreadable");
    }

    [SqlServerFact]
    public async Task A_part_with_an_endless_header_line_is_a_bad_request_not_a_server_error()
    {
        var response = await PostRawAsync(
            "multipart/form-data; boundary=x",
            Ascii("--x\r\nContent-Disposition: form-data; name=\"file\"; filename=\"" + new string('a', 40_000) + ".pdf\"\r\n\r\n%PDF-1.7\r\n--x--\r\n"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void An_unreadable_body_is_answered_by_what_went_wrong()
    {
        // The chunked-body case cannot be made to fail like this on the in-memory test server (it has no Kestrel body limit),
        // so the mapping is checked directly.
        static int StatusOf(Exception exception) =>
            ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)Api.Documents.DocumentsController.UnreadableUpload(exception, 1024)).StatusCode!.Value;

        StatusOf(new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge)).ShouldBe(413);
        StatusOf(new BadHttpRequestException("Reading the request body timed out.", StatusCodes.Status408RequestTimeout)).ShouldBe(408);
        StatusOf(new BadHttpRequestException("Unexpected end of request content.")).ShouldBe(400);
        StatusOf(new InvalidDataException("Form value count limit 1024 exceeded.")).ShouldBe(400);
        StatusOf(new IOException("The client closed the connection.")).ShouldBe(400);
    }
}

public class DocumentLimitTests : IClassFixture<SmallUploadApiFactory>, IClassFixture<LowUploadRateApiFactory>, IAsyncLifetime
{
    private readonly SmallUploadApiFactory _small;
    private readonly LowUploadRateApiFactory _lowRate;
    private SeededWorld _smallWorld = null!;
    private SeededWorld _rateWorld = null!;

    public DocumentLimitTests(SmallUploadApiFactory small, LowUploadRateApiFactory lowRate)
    {
        _small = small;
        _lowRate = lowRate;
    }

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _smallWorld = await SeededWorld.LoadAsync(_small);
            _rateWorld = await SeededWorld.LoadAsync(_lowRate);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [SqlServerFact]
    public async Task A_file_exactly_at_the_cap_is_accepted_and_one_byte_more_is_a_413_that_leaves_nothing()
    {
        var atCap = await PdfUploads.UploadAsync(_smallWorld.Client, _smallWorld.Manager.Token, _smallWorld.CircularsId, "cap.pdf", PdfUploads.Pdf(2048));
        var over = await PdfUploads.UploadAsync(_smallWorld.Client, _smallWorld.Manager.Token, _smallWorld.CircularsId, "over.pdf", PdfUploads.Pdf(2049));

        atCap.StatusCode.ShouldBe(HttpStatusCode.Created);
        over.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        JsonDocument.Parse(await over.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString().ShouldBe("Document.TooLarge");
        Directory.GetFiles(_small.StorageRoot, "*", SearchOption.AllDirectories).Length.ShouldBe(1);
    }

    [SqlServerFact]
    public async Task A_request_far_over_the_cap_is_refused_before_it_is_read()
    {
        var response = await PdfUploads.UploadAsync(_smallWorld.Client, _smallWorld.Manager.Token, _smallWorld.CircularsId, "huge.pdf", PdfUploads.Pdf(3 * 1024 * 1024));

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString().ShouldBe("Request.TooLarge");
    }

    [SqlServerFact]
    public async Task Uploads_are_limited_per_user_and_one_user_cannot_use_up_anothers_allowance()
    {
        var manager = _rateWorld.Manager.Token;
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            statuses.Add((await PdfUploads.UploadAsync(_rateWorld.Client, manager, _rateWorld.CircularsId, $"rate-{i}.pdf")).StatusCode);
        }

        statuses.ShouldBe([HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.TooManyRequests]);
        var limited = await PdfUploads.UploadAsync(_rateWorld.Client, manager, _rateWorld.CircularsId, "rate-4.pdf");
        limited.Headers.RetryAfter.ShouldNotBeNull();
        (await PdfUploads.UploadAsync(_rateWorld.Client, _rateWorld.Admin.Token, _rateWorld.CircularsId, "admin.pdf")).StatusCode.ShouldBe(HttpStatusCode.Created);
    }
}

/// <summary>A4: the dispatcher job publishes what an upload left in the outbox.</summary>
public class DocumentDispatchTests(DispatchingApiFactory factory) : IClassFixture<DispatchingApiFactory>, IAsyncLifetime
{
    private SeededWorld _world = null!;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<T> Eventually<T>(Func<Task<T>> read, Func<T, bool> done, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var value = await read();
        while (!done(value) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            value = await read();
        }

        return value;
    }

    private async Task<DocumentSummary> Document(Guid id) =>
        await ApiClient.ReadAsync<DocumentSummary>(await _world.Client.GetAsync($"/api/documents/{id}", _world.Admin.Token));

    [SqlServerFact]
    public async Task An_uploaded_document_is_published_and_moves_to_processing()
    {
        var uploaded = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "dispatch.pdf");

        var processing = await Eventually(() => Document(uploaded.Id), d => d.Status == DocumentStatus.Processing);

        processing.Status.ShouldBe(DocumentStatus.Processing);
        var sent = factory.Publisher.Published.Single(p => p.Payload.Contains(uploaded.Id.ToString()));
        sent.RoutingKey.ShouldBe("document.uploaded");
        var payload = JsonDocument.Parse(sent.Payload).RootElement;
        payload.GetProperty("documentId").GetGuid().ShouldBe(uploaded.Id);
        payload.GetProperty("fileName").GetString().ShouldBe("dispatch.pdf");
        sent.CorrelationId.ShouldBe(payload.GetProperty("correlationId").GetString());

        await PdfUploads.MarkIngestedAsync(factory, uploaded.Id, 3);
        (await Document(uploaded.Id)).Status.ShouldBe(DocumentStatus.Ready);
    }

    [SqlServerFact]
    public async Task When_the_broker_is_down_the_message_stays_and_goes_out_when_it_is_back()
    {
        factory.Publisher.FailNext = 1;
        var uploaded = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "retry.pdf");

        var processing = await Eventually(() => Document(uploaded.Id), d => d.Status == DocumentStatus.Processing, seconds: 20);

        processing.Status.ShouldBe(DocumentStatus.Processing);
        factory.Publisher.Published.Count(p => p.Payload.Contains(uploaded.Id.ToString())).ShouldBe(1);
    }

    [SqlServerFact]
    public async Task A_delete_is_published_after_its_upload_in_that_order()
    {
        var uploaded = await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "order.pdf");
        // Not ignored any more: a delete that raced the dispatcher used to answer 409 and this test then timed out instead.
        var deleted = await _world.Client.SendAsync(HttpMethod.Delete, $"/api/documents/{uploaded.Id}", null, _world.Manager.Token);
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var both = await Eventually(
            () => Task.FromResult(factory.Publisher.Published.Where(p => p.Payload.Contains(uploaded.Id.ToString())).ToList()),
            sent => sent.Count >= 2);

        both.Select(p => p.RoutingKey).ShouldBe(["document.uploaded", "document.deleted"]);
    }

    [SqlServerFact]
    public async Task A_message_that_cannot_be_published_is_logged_so_a_broker_outage_is_not_silent()
    {
        // The dispatcher only recorded the failure in the outbox row; with the broker down (or switched off) nobody saw anything
        // until the documents timed out half an hour later.
        var from = factory.Sink.Events.Count; // other tests of this fixture also provoke publish failures
        factory.Publisher.FailNext = 1;
        await PdfUploads.UploadOkAsync(_world.Client, _world.Manager.Token, _world.CircularsId, "outage.pdf");

        var warnings = await Eventually(
            () => Task.FromResult(factory.Sink.Events
                .Skip(from)
                .Where(e => e.Level == LogEventLevel.Warning)
                .Select(e => e.RenderMessage(System.Globalization.CultureInfo.InvariantCulture))
                .Where(m => m.Contains("could not be published", StringComparison.Ordinal))
                .ToList()),
            found => found.Count > 0);

        warnings.ShouldNotBeEmpty("the dispatcher said nothing about the failed publish");
        warnings.ShouldAllBe(m => m.Contains("IOException", StringComparison.Ordinal) && !m.Contains("broker unreachable", StringComparison.Ordinal));
    }
}
