namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>A [Fact] that needs SQL Server. Skipped (with the reason) where none exists, unless CI requires it.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (!SqlServerTestHost.IsAvailable(out var reason) && !SqlServerTestHost.IsRequired)
        {
            Skip = reason;
        }
    }
}

/// <summary>A [Theory] that needs SQL Server. See <see cref="SqlServerFactAttribute"/>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SqlServerTheoryAttribute : TheoryAttribute
{
    public SqlServerTheoryAttribute()
    {
        if (!SqlServerTestHost.IsAvailable(out var reason) && !SqlServerTestHost.IsRequired)
        {
            Skip = reason;
        }
    }
}
