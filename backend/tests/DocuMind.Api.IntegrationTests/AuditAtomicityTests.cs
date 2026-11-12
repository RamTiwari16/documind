using DocuMind.Api.Folders;
using Microsoft.Data.SqlClient;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Acceptance criterion A9: "a failure to write the audit row rolls back the change". The change and its audit row are saved in
/// ONE unit of work, so if the audit insert fails the change must not persist. A trigger that rejects one audit action forces
/// exactly that failure against the real database.
/// </summary>
public class AuditAtomicityTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string TriggerName = "trg_test_block_folder_audit";
    private SeededWorld _world = null!;

    public async Task InitializeAsync()
    {
        if (SqlServerTestHost.IsAvailable(out _))
        {
            _world = await SeededWorld.LoadAsync(factory);
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(factory.DatabaseConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    [SqlServerFact]
    public async Task When_the_audit_row_cannot_be_written_the_folder_is_not_created()
    {
        var name = $"Atomic {Guid.NewGuid():N}";
        await ExecuteAsync(
            $"CREATE TRIGGER [{TriggerName}] ON dbo.AuditLogs AFTER INSERT AS " +
            "IF EXISTS (SELECT 1 FROM inserted WHERE Action = N'folder.created') THROW 50001, N'audit blocked', 1;");
        try
        {
            var blocked = await _world.Client.PostAsync("/api/folders", new CreateFolderRequest(name, null), _world.Admin.Token);

            blocked.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            var folders = await ApiClient.ReadAsync<List<Application.Folders.FolderSummary>>(await _world.Client.GetAsync("/api/folders", _world.Admin.Token));
            folders.ShouldNotContain(f => f.Name == name); // the change was rolled back with its audit row
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER [{TriggerName}]");
        }

        // With the failure gone the same request works, and its audit row is written together with the folder.
        var created = await _world.Client.PostAsync("/api/folders", new CreateFolderRequest(name, null), _world.Admin.Token);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [SqlServerFact]
    public async Task When_the_audit_row_cannot_be_written_a_permission_change_does_not_persist()
    {
        var folder = (await ApiClient.ReadAsync<Application.Folders.FolderSummary>(
            await _world.Client.PostAsync("/api/folders", new CreateFolderRequest($"Atomic {Guid.NewGuid():N}", null), _world.Admin.Token))).Id;
        await ExecuteAsync(
            $"CREATE TRIGGER [{TriggerName}] ON dbo.AuditLogs AFTER INSERT AS " +
            "IF EXISTS (SELECT 1 FROM inserted WHERE Action = N'folder.permissions_changed') THROW 50001, N'audit blocked', 1;");
        try
        {
            var blocked = await _world.Client.PutAsync(
                $"/api/folders/{folder}/permissions",
                new SetPermissionsRequest([new GrantDto(_world.Manager.User.Id, Domain.Folders.FolderAccessLevel.Write)]),
                _world.Admin.Token);

            blocked.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER [{TriggerName}]");
        }

        var entries = await ApiClient.ReadAsync<List<Application.Folders.FolderGrantEntry>>(
            await _world.Client.GetAsync($"/api/folders/{folder}/permissions", _world.Admin.Token));
        entries.ShouldBeEmpty(); // no grant without its audit row
    }
}
