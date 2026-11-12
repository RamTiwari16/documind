using Testcontainers.RabbitMq;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>
/// Finds a real RabbitMQ for the broker tests (ADR-007: the dead-letter and retry behaviour is the broker's, so a fake proves
/// nothing). Order: DOCUMIND_TEST_RABBITMQ (<c>host:port:user:password</c>), then a Testcontainers RabbitMQ (Docker).
/// Without either the broker tests are skipped; CI sets DOCUMIND_REQUIRE_RABBITMQ so that a missing broker FAILS the run.
/// </summary>
internal static class RabbitMqTestHost
{
    public const string ConnectionVariable = "DOCUMIND_TEST_RABBITMQ";
    public const string RequiredVariable = "DOCUMIND_REQUIRE_RABBITMQ";

    // The same pin as docker-compose.yml.
    private const string ContainerImage = "rabbitmq:4.3.7-management";

    private static readonly Lazy<BrokerSettings> Broker = new(StartOrFind);
    private static RabbitMqContainer? _container;

    public static bool IsRequired => Environment.GetEnvironmentVariable(RequiredVariable) == "1";

    /// <summary>Cheap and synchronous, for the skip attributes. Starts nothing.</summary>
    public static bool IsAvailable(out string reason)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)) || SqlServerTestHost.DockerLooksReachable())
        {
            reason = string.Empty;
            return true;
        }

        reason = $"No RabbitMQ available for broker tests. Set {ConnectionVariable}=host:port:user:password or install Docker (Testcontainers).";
        return false;
    }

    /// <summary>The broker to use; started on first use and shared by every broker test.</summary>
    public static BrokerSettings Settings => Broker.Value;

    private static BrokerSettings StartOrFind()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            var parts = fromEnvironment.Split(':', 4);
            return new BrokerSettings(parts[0], int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), parts[2], parts[3]);
        }

        _container = new RabbitMqBuilder(ContainerImage).Build();
        _container.StartAsync().GetAwaiter().GetResult();
        var uri = new Uri(_container.GetConnectionString());
        var credentials = uri.UserInfo.Split(':', 2);
        return new BrokerSettings(uri.Host, uri.Port, Uri.UnescapeDataString(credentials[0]), Uri.UnescapeDataString(credentials[1]));
    }

    internal sealed record BrokerSettings(string Host, int Port, string User, string Password);
}

/// <summary>A [Fact] that needs a RabbitMQ. Skipped (with the reason) where none exists, unless CI requires one.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RabbitMqFactAttribute : FactAttribute
{
    public RabbitMqFactAttribute()
    {
        if (!RabbitMqTestHost.IsAvailable(out var reason) && !RabbitMqTestHost.IsRequired)
        {
            Skip = reason;
        }
    }
}

/// <summary>A [Fact] that needs both a RabbitMQ and a SQL Server (the whole loop through the API).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BrokerAndSqlServerFactAttribute : FactAttribute
{
    public BrokerAndSqlServerFactAttribute()
    {
        if (!RabbitMqTestHost.IsAvailable(out var brokerReason) && !RabbitMqTestHost.IsRequired)
        {
            Skip = brokerReason;
        }
        else if (!SqlServerTestHost.IsAvailable(out var sqlReason) && !SqlServerTestHost.IsRequired)
        {
            Skip = sqlReason;
        }
    }
}

/// <summary>Broker tests share queue names on one broker, so they must not run side by side.</summary>
[CollectionDefinition(Name)]
public sealed class OneBrokerAtATime
{
    public const string Name = "RabbitMQ";
}
