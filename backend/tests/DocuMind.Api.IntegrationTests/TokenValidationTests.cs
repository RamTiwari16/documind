using DocuMind.Domain.Contracts.Identity;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DocuMind.Api.IntegrationTests;

/// <summary>Acceptance criterion A4: forged, expired, tampered and stale access tokens never get in.</summary>
public class TokenValidationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private ApiClient Client => factory.NewClient();

    /// <summary>The claims of a REAL admin session, so a forged token can match it exactly except for the one thing under test.</summary>
    private async Task<TokenForge.Spec> GenuineAdminSpecAsync()
    {
        var jwt = new JsonWebToken(await Client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword));
        return new TokenForge.Spec
        {
            Subject = jwt.GetClaim("sub").Value,
            SecurityStamp = jwt.GetClaim("sstamp").Value,
            Role = "Admin",
        };
    }

    private async Task<HttpStatusCode> AdminCallWithAsync(string token) =>
        (await Client.GetAsync("/api/admin/users", token)).StatusCode;

    [SqlServerFact]
    public async Task The_forging_harness_itself_produces_a_token_the_server_accepts()
    {
        // Control: if this failed, every "rejected" assertion below would be meaningless.
        var spec = await GenuineAdminSpecAsync();

        (await AdminCallWithAsync(TokenForge.Sign(spec, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task A_token_signed_with_another_key_is_rejected()
    {
        var spec = await GenuineAdminSpecAsync();

        (await AdminCallWithAsync(TokenForge.Sign(spec, TestSecrets.HexKey()))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_token_with_the_wrong_issuer_or_audience_is_rejected()
    {
        var spec = await GenuineAdminSpecAsync();

        (await AdminCallWithAsync(TokenForge.Sign(spec with { Issuer = "someone-else" }, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
        (await AdminCallWithAsync(TokenForge.Sign(spec with { Audience = "another-api" }, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task An_expired_token_is_rejected_and_a_token_from_the_future_is_rejected()
    {
        var spec = await GenuineAdminSpecAsync();
        var past = spec with { NotBefore = DateTime.UtcNow.AddHours(-2), Expires = DateTime.UtcNow.AddHours(-1) };
        var future = spec with { NotBefore = DateTime.UtcNow.AddHours(1), Expires = DateTime.UtcNow.AddHours(2) };

        (await AdminCallWithAsync(TokenForge.Sign(past, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
        (await AdminCallWithAsync(TokenForge.Sign(future, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task An_unsigned_alg_none_token_claiming_admin_is_rejected()
    {
        var spec = await GenuineAdminSpecAsync();

        (await AdminCallWithAsync(TokenForge.Unsigned(spec))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_token_signed_with_a_different_algorithm_even_with_the_right_key_is_rejected()
    {
        var spec = await GenuineAdminSpecAsync();

        var hs512 = TokenForge.Sign(spec with { Algorithm = SecurityAlgorithms.HmacSha512 }, factory.JwtSigningKey);

        (await AdminCallWithAsync(hs512)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task Editing_the_role_in_a_genuine_token_breaks_the_signature()
    {
        var client = Client;
        var viewerToken = await client.TokenForAsync(ApiFactory.ViewerEmail, factory.ViewerPassword);

        var tampered = TokenForge.TamperedPayload(viewerToken, "\"role\":\"Viewer\"", "\"role\":\"Admin\"");

        tampered.ShouldNotBe(viewerToken);
        (await AdminCallWithAsync(tampered)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_correctly_signed_token_whose_security_stamp_is_wrong_or_missing_is_rejected()
    {
        var spec = await GenuineAdminSpecAsync();

        (await AdminCallWithAsync(TokenForge.Sign(spec with { SecurityStamp = "an-old-stamp" }, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
        (await AdminCallWithAsync(TokenForge.Sign(spec with { SecurityStamp = null }, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_correctly_signed_token_for_a_user_that_does_not_exist_is_rejected()
    {
        var spec = (await GenuineAdminSpecAsync()) with { Subject = Guid.NewGuid().ToString() };

        (await AdminCallWithAsync(TokenForge.Sign(spec, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_correctly_signed_token_claiming_a_higher_role_than_the_user_has_cannot_reach_admin_endpoints_it_has_no_stamp_for()
    {
        // The attacker knows nothing server-side, so cannot produce the stamp. (Role claims are only trusted together with it.)
        var client = Client;
        var viewer = new JsonWebToken(await client.TokenForAsync(ApiFactory.ViewerEmail, factory.ViewerPassword));
        var withAdminRole = new TokenForge.Spec { Subject = viewer.GetClaim("sub").Value, Role = "Admin", SecurityStamp = "guess" };

        (await AdminCallWithAsync(TokenForge.Sign(withAdminRole, factory.JwtSigningKey))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SqlServerFact]
    public async Task A_role_change_ends_the_users_old_access_token_and_refresh_token_at_once()
    {
        var client = Client;
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var password = TestSecrets.Password();
        var user = await client.CreateUserAsync(admin, Role.Manager, password);
        var session = await client.LoginAsync(user.Email, password);
        (await client.GetAsync("/api/folders", session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var change = await client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = "Viewer" }, admin);

        change.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetAsync("/api/me", session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.RefreshAsync(session.RefreshCookie)).Response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var fresh = await client.LoginAsync(user.Email, password);
        fresh.Body!.User.Role.ShouldBe(Role.Viewer);
        (await client.GetAsync("/api/me", fresh.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SqlServerFact]
    public async Task A_demoted_admins_old_token_can_no_longer_reach_admin_endpoints()
    {
        var client = Client;
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var password = TestSecrets.Password();
        var secondAdmin = await client.CreateUserAsync(admin, Role.Admin, password);
        var oldToken = await client.TokenForAsync(secondAdmin.Email, password);
        (await AdminCallWithAsync(oldToken)).ShouldBe(HttpStatusCode.OK);

        (await client.PutAsync($"/api/admin/users/{secondAdmin.Id}/role", new { role = "Viewer" }, admin)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await AdminCallWithAsync(oldToken)).ShouldBe(HttpStatusCode.Unauthorized);
    }
}
