using DocuMind.Application.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Makes ONE role change lose its race for real: just before EF Core saves the user row, the row's concurrency stamp is changed
/// inside the same transaction, exactly as a login failure landing in that window would. Disarmed after it fires.
/// </summary>
public sealed class StaleStampInterceptor : SaveChangesInterceptor
{
    private readonly object _sync = new();
    private Guid _target;

    public void ArmFor(Guid userId)
    {
        lock (_sync)
        {
            _target = userId;
        }
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Guid target;
        lock (_sync)
        {
            target = _target;
        }

        var context = eventData.Context;
        if (target != Guid.Empty && context is not null &&
            context.ChangeTracker.Entries<ApplicationUser>().Any(e => e.State == EntityState.Modified && e.Entity.Id == target))
        {
            lock (_sync)
            {
                _target = Guid.Empty; // fire once
            }

            var other = Guid.NewGuid().ToString();
            await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE AspNetUsers SET ConcurrencyStamp = {other} WHERE Id = {target}", cancellationToken);
        }

        return result;
    }
}

public sealed class StaleStampApiFactory : ApiFactory
{
    public StaleStampInterceptor Interceptor { get; } = new();

    protected override void ConfigureExtraServices(IServiceCollection services) =>
        services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(Interceptor));
}

/// <summary>A role change that loses a race on the user row is a retryable 409 with nothing changed and nothing audited, not a 500.</summary>
public class RoleChangeConflictTests(StaleStampApiFactory factory) : IClassFixture<StaleStampApiFactory>
{
    [SqlServerFact]
    public async Task A_role_change_that_loses_a_race_on_the_user_row_answers_409_and_changes_nothing()
    {
        var client = factory.NewClient();
        var admin = await client.TokenForAsync(ApiFactory.AdminEmail, factory.AdminPassword);
        var user = await client.CreateUserAsync(admin, Role.Viewer);

        factory.Interceptor.ArmFor(user.Id);
        var lost = await client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = "manager" }, admin);

        lost.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ApiClient.ReadJsonAsync(lost)).GetProperty("code").GetString().ShouldBe("Request.Conflict");
        (await RoleChangeRowsAsync(client, admin, user.Id)).ShouldBe(0); // rolled back with the rest: nothing audited

        var retried = await client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = "manager" }, admin);

        retried.StatusCode.ShouldBe(HttpStatusCode.NoContent); // the race was one-off: a plain retry works
        (await RoleChangeRowsAsync(client, admin, user.Id)).ShouldBe(1);
    }

    private static async Task<int> RoleChangeRowsAsync(ApiClient client, string admin, Guid userId)
    {
        var rows = (await ApiClient.ReadAsync<PagedResultOf<AuditLogItem>>(
            await client.GetAsync("/api/admin/audit?action=user.role_changed&pageSize=200", admin))).Items;
        return rows.Count(r => r.ResourceId == userId.ToString());
    }
}
