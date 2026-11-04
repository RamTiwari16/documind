using DocuMind.Api.IntegrationTests.Support;

namespace DocuMind.Api.IntegrationTests;

public class HealthEndpointTests(NoDatabaseApiFactory factory) : IClassFixture<NoDatabaseApiFactory>
{
    [Fact]
    public async Task Health_endpoint_returns_ok_without_authentication_and_without_a_database()
    {
        var client = factory.NewClient();

        using var response = await client.GetAsync("/health");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("Healthy");
    }

    [Fact]
    public async Task An_unknown_route_does_not_reveal_itself_to_a_signed_out_caller()
    {
        var client = factory.NewClient();

        using var response = await client.GetAsync("/does-not-exist");

        // Default-deny: even a route that does not exist asks for authentication, so probing cannot map the API.
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
