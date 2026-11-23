using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// Acceptance criterion N7 (database half), on a real SQL Server: the migration creates <c>UserMemories</c> as the plan pins it and adds
/// <c>Chats.SummarizedMessageCount</c>. That the model has no pending changes is already asserted by
/// <see cref="SeedingAndMigrationTests"/>, which therefore also covers the new migration.
/// </summary>
public class MemorySchemaTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<List<T>> Query<T>(string sql)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.SqlQueryRaw<T>(sql).ToListAsync();
    }

    [SqlServerFact]
    public async Task The_memories_table_has_exactly_the_planned_columns()
    {
        var columns = await Query<string>("SELECT COLUMN_NAME AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = N'UserMemories'");

        columns.ShouldBe(["Id", "UserId", "Text", "CreatedAt"], ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task The_memory_text_is_a_required_nvarchar_of_200()
    {
        var type = await Query<string>("SELECT DATA_TYPE AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = N'UserMemories' AND COLUMN_NAME = N'Text'");
        var length = await Query<int>("SELECT CHARACTER_MAXIMUM_LENGTH AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = N'UserMemories' AND COLUMN_NAME = N'Text'");
        var nullable = await Query<string>("SELECT IS_NULLABLE AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = N'UserMemories' AND COLUMN_NAME = N'Text'");

        type.ShouldBe(["nvarchar"]);
        length.ShouldBe([200]);
        nullable.ShouldBe(["NO"]);
    }

    [SqlServerFact]
    public async Task A_users_memories_are_found_by_an_index_on_user_and_creation_time()
    {
        var keyColumns = await Query<string>(
            """
            SELECT COL_NAME(ic.object_id, ic.column_id) AS [Value]
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID(N'dbo.UserMemories') AND i.is_primary_key = 0 AND ic.is_included_column = 0
            ORDER BY ic.key_ordinal
            """);

        keyColumns.ShouldBe(["UserId", "CreatedAt"]);
    }

    [SqlServerFact]
    public async Task The_memories_table_has_no_foreign_key_to_or_from_another_module()
    {
        var count = await Query<int>(
            """
            SELECT COUNT(*) AS [Value] FROM sys.foreign_keys
            WHERE parent_object_id = OBJECT_ID(N'dbo.UserMemories') OR referenced_object_id = OBJECT_ID(N'dbo.UserMemories')
            """);

        count.ShouldBe([0]);
    }

    [SqlServerFact]
    public async Task A_chat_has_a_required_count_of_summarised_messages_that_starts_at_zero()
    {
        var type = await Query<string>("SELECT DATA_TYPE AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = N'Chats' AND COLUMN_NAME = N'SummarizedMessageCount'");
        var nullable = await Query<string>("SELECT IS_NULLABLE AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = N'Chats' AND COLUMN_NAME = N'SummarizedMessageCount'");
        var defaultValue = await Query<string>("SELECT COLUMN_DEFAULT AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = N'Chats' AND COLUMN_NAME = N'SummarizedMessageCount'");

        type.ShouldBe(["int"]);
        nullable.ShouldBe(["NO"]);
        defaultValue.Single().ShouldContain("0");
    }
}
