using System.Net.Http.Json;
using System.Text.Json;
using DocuMind.Api.Identity;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Acceptance criteria A1, A2, A3 and GET /api/me: login, refresh rotation, logout.</summary>
public class AuthEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private ApiClient Client => factory.NewClient();

    // --- POST /api/auth/login --------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Login_with_valid_credentials_returns_200_a_token_and_the_profile()
    {
        var login = await Client.LoginAsync(ApiFactory.ManagerEmail, factory.ManagerPassword);

        login.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        login.Body!.TokenType.ShouldBe("Bearer");
        login.Body.ExpiresIn.ShouldBeInRange(890, 900);
        login.Body.User.Email.ShouldBe(ApiFactory.ManagerEmail);
        login.Body.User.Role.ShouldBe(Role.Manager);
    }

    [SqlServerFact]
    public async Task The_login_body_has_no_refresh_token_and_no_security_stamp()
    {
        var login = await Client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);
        var text = await login.Response.Content.ReadAsStringAsync();

        login.RefreshCookie.ShouldNotBeNull();
        text.ShouldNotContain(login.RefreshCookie);
        text.ShouldNotContain("refresh", Case.Insensitive);
        text.ShouldNotContain("stamp", Case.Insensitive);
        text.ShouldNotContain("password", Case.Insensitive);
    }

    [SqlServerFact]
    public async Task The_refresh_cookie_is_httponly_secure_samesite_strict_scoped_to_the_auth_path_and_lives_seven_days()
    {
        var login = await Client.LoginAsync(ApiFactory.AdminEmail, factory.AdminPassword);

        var header = ApiClient.SetCookieHeader(login.Response).ShouldNotBeNull().ToLowerInvariant();

        header.ShouldContain("httponly");
        header.ShouldContain("secure");
        header.ShouldContain("samesite=strict");
        header.ShouldContain("path=/api/auth");

        var expires = DateTimeOffset.Parse(
            header.Split(';').Select(p => p.Trim()).Single(p => p.StartsWith("expires=", StringComparison.Ordinal))["expires=".Length..],
            System.Globalization.CultureInfo.InvariantCulture);
        (expires - DateTimeOffset.UtcNow).ShouldBeInRange(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(2), TimeSpan.FromDays(7));
    }

    [SqlServerFact]
    public async Task The_access_token_is_a_signed_15_minute_hs256_jwt_with_the_expected_claims()
    {
        var login = await Client.LoginAsync(ApiFactory.AdminEmail, factory.AdminPassword);

        var jwt = new JsonWebToken(login.AccessToken);

        jwt.Alg.ShouldBe("HS256");
        jwt.Issuer.ShouldBe("documind");
        jwt.Audiences.ShouldBe(["documind-api"]);
        jwt.GetClaim("sub").Value.ShouldBe(login.Body!.User.Id.ToString());
        jwt.GetClaim("role").Value.ShouldBe("Admin");
        jwt.GetClaim("email").Value.ShouldBe(ApiFactory.AdminEmail);
        jwt.GetClaim("sstamp").Value.ShouldNotBeNullOrWhiteSpace();
        (jwt.ValidTo - jwt.ValidFrom).ShouldBe(TimeSpan.FromMinutes(15), TimeSpan.FromSeconds(5));
    }

    [SqlServerFact]
    public async Task The_token_carries_a_fingerprint_of_the_security_stamp_never_the_stamp_itself()
    {
        var login = await Client.LoginAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        using var scope = factory.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AsNoTracking().SingleAsync(u => u.Email == ApiFactory.AdminEmail);

        var claim = new JsonWebToken(login.AccessToken).GetClaim("sstamp").Value;

        claim.ShouldNotBe(user.SecurityStamp);
        claim.ShouldBe(SecurityStampFingerprint.Of(user.SecurityStamp!));
        System.Text.Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(login.AccessToken.Split('.')[1]))
            .ShouldNotContain(user.SecurityStamp!);
    }

    [SqlServerFact]
    public async Task A_wrong_password_and_an_unknown_email_return_the_same_401_and_set_no_cookie()
    {
        var wrongPassword = await Client.LoginAsync(ApiFactory.ViewerEmail, "Wrong-Passw0rd-123");
        var unknownEmail = await Client.LoginAsync("nobody@documind.test", "Wrong-Passw0rd-123");

        wrongPassword.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        unknownEmail.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        wrongPassword.RefreshCookie.ShouldBeNull();
        unknownEmail.RefreshCookie.ShouldBeNull();

        var first = await ApiClient.ReadJsonAsync(wrongPassword.Response);
        var second = await ApiClient.ReadJsonAsync(unknownEmail.Response);
        first.GetProperty("code").GetString().ShouldBe("Auth.InvalidCredentials");
        second.GetProperty("code").GetString().ShouldBe(first.GetProperty("code").GetString());
        second.GetProperty("detail").GetString().ShouldBe(first.GetProperty("detail").GetString());
        second.GetProperty("title").GetString().ShouldBe(first.GetProperty("title").GetString());
    }

    [SqlServerTheory]
    [InlineData("""{}""")]
    [InlineData("""{"email":"","password":""}""")]
    [InlineData("""{"email":"a@b.c"}""")]
    public async Task Login_with_missing_fields_returns_400_with_field_errors(string body)
    {
        var response = await Client.SendAsync(HttpMethod.Post, "/api/auth/login", body);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await ApiClient.ReadJsonAsync(response);
        problem.GetProperty("code").GetString().ShouldBe("Validation.Failed");
        problem.GetProperty("errors").EnumerateObject().ShouldNotBeEmpty();
    }

    [SqlServerFact]
    public async Task Login_with_malformed_json_returns_400_problem_details()
    {
        var response = await Client.SendAsync(HttpMethod.Post, "/api/auth/login", "{ not json");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
    }

    // --- GET /api/me -------------------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Me_returns_401_without_a_token_and_with_a_garbage_token()
    {
        (await Client.GetAsync("/api/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Client.GetAsync("/api/me", "not.a.jwt")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerTheory]
    [InlineData(ApiFactory.AdminEmail, Role.Admin)]
    [InlineData(ApiFactory.ManagerEmail, Role.Manager)]
    [InlineData(ApiFactory.ViewerEmail, Role.Viewer)]
    public async Task Me_returns_the_callers_own_profile_for_every_role(string email, Role role)
    {
        var client = Client;
        var password = email switch
        {
            ApiFactory.AdminEmail => factory.AdminPassword,
            ApiFactory.ManagerEmail => factory.ManagerPassword,
            _ => factory.ViewerPassword,
        };

        var response = await client.GetAsync("/api/me", await client.TokenForAsync(email, password));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var profile = await ApiClient.ReadAsync<UserProfile>(response);
        profile.Email.ShouldBe(email);
        profile.Role.ShouldBe(role);
        profile.Department.ShouldNotBeNullOrWhiteSpace();
        profile.Language.ShouldBeOneOf("en", "hi");
    }

    [SqlServerFact]
    public async Task A_signed_in_caller_gets_a_problem_details_404_for_an_unknown_route()
    {
        var client = Client;

        var response = await client.GetAsync("/api/nothing-here", await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // --- POST /api/auth/refresh --------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Refresh_rotates_the_cookie_and_returns_a_new_working_access_token()
    {
        var client = Client;
        var login = await client.LoginAsync(ApiFactory.ManagerEmail, factory.ManagerPassword);

        var refreshed = await client.RefreshAsync(login.RefreshCookie);

        refreshed.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
        refreshed.RefreshCookie.ShouldNotBeNull().ShouldNotBe(login.RefreshCookie);
        refreshed.AccessToken.ShouldNotBe(login.AccessToken);
        (await client.GetAsync("/api/me", refreshed.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task Refresh_can_be_chained_each_new_cookie_works_once()
    {
        var client = Client;
        var current = (await client.LoginAsync(ApiFactory.ManagerEmail, factory.ManagerPassword)).RefreshCookie;

        for (var i = 0; i < 3; i++)
        {
            var next = await client.RefreshAsync(current);
            next.Response.StatusCode.ShouldBe(HttpStatusCode.OK);
            current = next.RefreshCookie;
        }
    }

    [SqlServerFact]
    public async Task Reusing_an_old_refresh_token_returns_401_and_revokes_the_whole_family()
    {
        var client = Client;
        var login = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);
        var first = await client.RefreshAsync(login.RefreshCookie);
        first.Response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var replay = await client.RefreshAsync(login.RefreshCookie); // an attacker (or a bug) presents the OLD token
        var legitimateNext = await client.RefreshAsync(first.RefreshCookie); // the real owner's newest token

        replay.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        legitimateNext.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task Reusing_an_old_token_does_not_disturb_the_same_users_other_logins()
    {
        var client = Client;
        var laptop = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);
        var phone = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);
        await client.RefreshAsync(laptop.RefreshCookie);

        await client.RefreshAsync(laptop.RefreshCookie); // replay on the laptop family

        (await client.RefreshAsync(phone.RefreshCookie)).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // right shape, never issued
    public async Task Refresh_with_a_missing_malformed_or_unknown_cookie_returns_401_and_clears_the_cookie(string? cookie)
    {
        var refreshed = await Client.RefreshAsync(cookie);

        refreshed.Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        ApiClient.SetCookieHeader(refreshed.Response).ShouldNotBeNull().ToLowerInvariant().ShouldContain($"{ApiClient.RefreshCookieName}=;");
    }

    [SqlServerFact]
    public async Task Two_parallel_refreshes_of_one_token_cannot_both_succeed()
    {
        var client = Client;
        var login = await client.LoginAsync(ApiFactory.ManagerEmail, factory.ManagerPassword);

        var results = await Task.WhenAll(client.RefreshAsync(login.RefreshCookie), client.RefreshAsync(login.RefreshCookie));

        results.Count(r => r.Response.StatusCode == HttpStatusCode.OK).ShouldBeLessThanOrEqualTo(1);
        // The loser is told it lost the race (409) or, if the winner had already committed, that the token is spent (401).
        results.ShouldContain(r => r.Response.StatusCode == HttpStatusCode.Unauthorized || r.Response.StatusCode == HttpStatusCode.Conflict);
    }

    [SqlServerFact]
    public async Task Refresh_from_a_foreign_origin_is_refused_even_with_a_valid_cookie()
    {
        var client = Client;
        var login = await client.LoginAsync(ApiFactory.ManagerEmail, factory.ManagerPassword);

        var evil = await client.RefreshAsync(login.RefreshCookie, origin: "https://evil.example");
        var good = await client.RefreshAsync(login.RefreshCookie, origin: "http://localhost:4200");

        evil.Response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ApiClient.ReadJsonAsync(evil.Response)).GetProperty("code").GetString().ShouldBe("Auth.ForeignOrigin");
        good.Response.StatusCode.ShouldBe(HttpStatusCode.OK); // the refused request did not burn the token
    }

    // --- POST /api/auth/logout ---------------------------------------------------------------------------------------

    [SqlServerFact]
    public async Task Logout_returns_204_clears_the_cookie_and_the_refresh_token_stops_working()
    {
        var client = Client;
        var login = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);

        var logout = await client.SendAsync(HttpMethod.Post, "/api/auth/logout", new { }, null, login.RefreshCookie);

        logout.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        ApiClient.SetCookieHeader(logout).ShouldNotBeNull().ToLowerInvariant().ShouldContain($"{ApiClient.RefreshCookieName}=;");
        (await client.RefreshAsync(login.RefreshCookie)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task Logout_without_a_cookie_is_still_204()
    {
        var response = await Client.SendAsync(HttpMethod.Post, "/api/auth/logout", new { });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [SqlServerFact]
    public async Task Logout_ends_only_that_session()
    {
        var client = Client;
        var laptop = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);
        var phone = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);

        await client.SendAsync(HttpMethod.Post, "/api/auth/logout", new { }, null, laptop.RefreshCookie);

        (await client.RefreshAsync(phone.RefreshCookie)).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task Logout_from_a_foreign_origin_is_refused_and_the_session_survives()
    {
        var client = Client;
        var login = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);

        var logout = await client.SendAsync(HttpMethod.Post, "/api/auth/logout", new { }, null, login.RefreshCookie, "https://evil.example");

        logout.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.RefreshAsync(login.RefreshCookie)).Response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task Logout_does_not_end_the_access_token_it_only_revokes_the_refresh_family()
    {
        var client = Client;
        var login = await client.LoginAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);

        await client.SendAsync(HttpMethod.Post, "/api/auth/logout", new { }, null, login.RefreshCookie);

        // Access tokens are short-lived (15 minutes) and stateless; ADR-002 documents this trade-off.
        (await client.GetAsync("/api/me", login.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static JsonElement Prop(JsonElement element, string name) => element.GetProperty(name);

    [SqlServerFact]
    public async Task Json_responses_use_camel_case_and_enum_names()
    {
        var client = Client;
        var response = await client.GetAsync("/api/me", await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword));

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Prop(json, "role").GetString().ShouldBe("Admin");
        Prop(json, "displayName").GetString().ShouldNotBeNullOrWhiteSpace();
    }
}
