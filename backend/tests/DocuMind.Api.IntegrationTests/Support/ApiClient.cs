using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocuMind.Api.Identity;
using DocuMind.Application.Identity;

namespace DocuMind.Api.IntegrationTests.Support;

public sealed record LoginResult(HttpResponseMessage Response, AuthResponse? Body, string? RefreshCookie)
{
    public string AccessToken => Body!.AccessToken;
}

/// <summary>Thin helper over HttpClient: JSON in and out, bearer token, explicit refresh cookie and headers.</summary>
public sealed class ApiClient(HttpClient http)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public HttpClient Http { get; } = http;

    public Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        object? body = null,
        string? bearer = null,
        string? refreshCookie = null,
        string? origin = null,
        IDictionary<string, string>? headers = null,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = body switch
            {
                HttpContent content => content,
                string raw => new StringContent(raw, System.Text.Encoding.UTF8, "application/json"),
                _ => JsonContent.Create(body, options: Json),
            };
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (refreshCookie is not null)
        {
            request.Headers.Add("Cookie", $"{RefreshCookieName}={refreshCookie}");
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        foreach (var (key, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.Add(key, value);
        }

        return Http.SendAsync(request, completion);
    }

    public const string RefreshCookieName = "documind_refresh";

    public Task<HttpResponseMessage> GetAsync(string url, string? bearer = null) => SendAsync(HttpMethod.Get, url, null, bearer);

    public Task<HttpResponseMessage> PostAsync(string url, object? body, string? bearer = null) =>
        SendAsync(HttpMethod.Post, url, body ?? new { }, bearer);

    public Task<HttpResponseMessage> PutAsync(string url, object? body, string? bearer = null) =>
        SendAsync(HttpMethod.Put, url, body ?? new { }, bearer);

    public async Task<LoginResult> LoginAsync(string email, string password)
    {
        var response = await PostAsync("/api/auth/login", new LoginRequest(email, password));
        var body = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<AuthResponse>(Json) : null;
        return new LoginResult(response, body, ReadRefreshCookie(response));
    }

    public async Task<string> TokenForAsync(string email, string password) => (await LoginAsync(email, password)).AccessToken;

    public async Task<LoginResult> RefreshAsync(string? cookie, string? origin = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/auth/refresh", new { }, null, cookie, origin);
        var body = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<AuthResponse>(Json) : null;
        return new LoginResult(response, body, ReadRefreshCookie(response));
    }

    /// <summary>The value of the refresh cookie a response sets, or null when it sets none (or clears it).</summary>
    public static string? ReadRefreshCookie(HttpResponseMessage response)
    {
        var header = SetCookieHeader(response);
        if (header is null)
        {
            return null;
        }

        var value = header.Split(';', 2)[0][(RefreshCookieName.Length + 1)..];
        return value.Length == 0 ? null : value;
    }

    /// <summary>The whole Set-Cookie header for the refresh cookie (to inspect its flags), or null.</summary>
    public static string? SetCookieHeader(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(v => v.StartsWith(RefreshCookieName + "=", StringComparison.Ordinal))
            : null;

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Json);

    // --- common set-up calls (as Admin) -----------------------------------------------------------------------------

    public async Task<UserProfile> CreateUserAsync(string adminToken, Domain.Contracts.Identity.Role role, string? password = null, string? email = null)
    {
        var address = email ?? $"user-{Guid.NewGuid():N}@documind.test";
        var response = await PostAsync(
            "/api/admin/users",
            new CreateUserRequest(address, "Test User", password ?? TestSecrets.Password(), role, "QA", "en"),
            adminToken);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await ReadAsync<UserProfile>(response);
    }
}
