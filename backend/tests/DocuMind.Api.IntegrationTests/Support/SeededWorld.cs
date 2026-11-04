using DocuMind.Application.Folders;
using DocuMind.Application.Identity;

namespace DocuMind.Api.IntegrationTests.Support;

public sealed record Session(string Token, UserProfile User, string RefreshCookie);

/// <summary>
/// The demo data every database starts with: three signed-in users and the two demo folders.
/// "Public Circulars": Manager Write, Viewer Read. "Internal Policies": Manager Read, Viewer none.
/// </summary>
public sealed class SeededWorld
{
    public required ApiClient Client { get; init; }

    public required Session Admin { get; init; }

    public required Session Manager { get; init; }

    public required Session Viewer { get; init; }

    public required Guid CircularsId { get; init; }

    public required Guid PoliciesId { get; init; }

    public static async Task<SeededWorld> LoadAsync(ApiFactory factory)
    {
        var client = factory.NewClient();
        var admin = await SignIn(client, ApiFactory.AdminEmail, factory.AdminPassword);
        var manager = await SignIn(client, ApiFactory.ManagerEmail, factory.ManagerPassword);
        var viewer = await SignIn(client, ApiFactory.ViewerEmail, factory.ViewerPassword);

        var folders = await ApiClient.ReadAsync<List<FolderSummary>>(await client.GetAsync("/api/folders", admin.Token));

        return new SeededWorld
        {
            Client = client,
            Admin = admin,
            Manager = manager,
            Viewer = viewer,
            CircularsId = folders.Single(f => f.Name == "Public Circulars").Id,
            PoliciesId = folders.Single(f => f.Name == "Internal Policies").Id,
        };
    }

    public static async Task<Session> SignIn(ApiClient client, string email, string password)
    {
        var login = await client.LoginAsync(email, password);
        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK, $"login of {email} failed");
        return new Session(login.AccessToken, login.Body!.User, login.RefreshCookie!);
    }

    public string TokenFor(string caller) => caller switch
    {
        "anonymous" => string.Empty,
        "viewer" => Viewer.Token,
        "manager" => Manager.Token,
        "admin" => Admin.Token,
        _ => throw new ArgumentOutOfRangeException(nameof(caller)),
    };
}
