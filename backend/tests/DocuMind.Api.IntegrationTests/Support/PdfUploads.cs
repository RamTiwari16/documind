using System.Net.Http.Headers;
using System.Text;
using DocuMind.Application.Documents;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>Uploads and document set-up for the API tests. The PDFs are just the bytes the API checks: a marker, then padding.</summary>
public static class PdfUploads
{
    public static byte[] Pdf(int length = 1024, string header = "%PDF-1.7\n")
    {
        var bytes = new byte[Math.Max(length, header.Length)];
        Encoding.ASCII.GetBytes(header).CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>A multipart/form-data body with the given parts, each as a file.</summary>
    public static MultipartFormDataContent Form(params (string Field, string FileName, byte[] Content)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (field, fileName, content) in files)
        {
            var part = new ByteArrayContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(part, field, fileName);
        }

        return form;
    }

    public static MultipartFormDataContent Form(string fileName, byte[]? content = null) => Form(("file", fileName, content ?? Pdf()));

    public static Task<HttpResponseMessage> UploadAsync(ApiClient client, string token, Guid folderId, string fileName = "Leave policy.pdf", byte[]? content = null) =>
        client.SendAsync(HttpMethod.Post, $"/api/folders/{folderId}/documents", Form(fileName, content), token);

    /// <summary>Uploads as the given caller and returns the created document (the call must succeed).</summary>
    public static async Task<DocumentSummary> UploadOkAsync(ApiClient client, string token, Guid folderId, string fileName = "Leave policy.pdf")
    {
        var response = await UploadAsync(client, token, folderId, fileName);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await ApiClient.ReadAsync<DocumentSummary>(response);
    }

    /// <summary>What the worker's "ingested" event does, applied through the same service the status consumer uses.</summary>
    public static async Task MarkIngestedAsync(ApiFactory factory, Guid documentId, int chunkCount = 6, params string[] injectionFlags)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IIngestionResultService>()
            .ApplyIngestedAsync(documentId, chunkCount, injectionFlags, CancellationToken.None);
    }

    public static async Task MarkFailedAsync(ApiFactory factory, Guid documentId, string errorCode = "Pdf.Encrypted")
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IIngestionResultService>()
            .ApplyFailedAsync(documentId, errorCode, CancellationToken.None);
    }
}
