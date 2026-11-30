using DocuMind.Application.Abstractions;
using DocuMind.Application.Audit;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Chats;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Contracts.Memories;
using DocuMind.Application.Contracts.Tools;
using DocuMind.Application.Documents;
using DocuMind.Application.Folders;
using DocuMind.Application.Identity;
using DocuMind.Application.Memories;
using DocuMind.Application.Tools;
using DocuMind.Infrastructure.Audit;
using DocuMind.Infrastructure.Chats;
using DocuMind.Infrastructure.Common;
using DocuMind.Infrastructure.Documents;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Messaging;
using DocuMind.Infrastructure.Persistence;
using DocuMind.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        // Configuration is read when the options are first used, not while services are registered.
        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName))
            .Configure(options => options.ConnectionString = configuration.GetConnectionString("Default") ?? string.Empty)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<DatabaseOptions>, DatabaseOptionsValidator>();

        services.AddDbContext<AppDbContext>((provider, options) =>
            options.UseSqlServer(provider.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString));
        services.AddScoped<IAppDbContext>(provider => provider.GetRequiredService<AppDbContext>());

        services
            .AddIdentityCore<ApplicationUser>(IdentityPolicy.Apply)
            .AddRoles<Microsoft.AspNetCore.Identity.IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>();

        services.AddOptions<JwtOptions>().Bind(configuration.GetSection(JwtOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<JwtOptions>, JwtOptionsValidator>();
        services.AddSingleton<IValidateOptions<AuthOptions>, AuthOptionsValidator>();
        services.AddOptions<AuthOptions>().Bind(configuration.GetSection(AuthOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<SeedOptions>().Bind(configuration.GetSection(SeedOptions.SectionName));

        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IAuthSettings, AuthSettings>();
        services.AddSingleton<IAccessTokenService, JwtAccessTokenService>();

        services.AddSingleton<LoginAttemptGate>();
        services.AddSingleton<DummyPasswordHash>();
        services.AddHostedService<DummyPasswordHashWarmUp>();
        services.AddScoped<IUserAccountService, UserAccountService>();
        services.AddScoped<IUserDirectory, UserDirectory>();
        services.AddScoped<ISessionValidator, SessionValidator>();
        services.AddScoped<IAuditTrail, AuditTrail>();
        services.AddScoped<IFolderAccessService, FolderAccessService>();
        services.AddScoped<IReadableFolders, ReadableFolders>();
        services.AddScoped<IUserMemories, UserMemories>();
        services.AddScoped<IActiveUsers, ActiveUsers>();
        services.AddScoped<IFolderCatalog, FolderCatalog>();
        services.AddScoped<IAuditStatistics, AuditStatisticsService>();

        AddAuditRetention(services, configuration);
        AddDocuments(services, configuration);
        AddChat(services, configuration);
        AddTools(services, configuration);

        services.AddScoped<DemoDataSeeder>();
        services.AddSingleton<DatabaseReadiness>();
        services.AddSingleton<DatabaseInitializer>();
        services.AddHostedService<DatabaseInitializerHostedService>();

        return services;
    }

    /// <summary>The audit retention setting and its purge job (spec component 19, ADR-012). Keeps everything unless a number of days is set.</summary>
    private static void AddAuditRetention(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<AuditOptions>, AuditOptionsValidator>();
        services.AddOptions<AuditOptions>().Bind(configuration.GetSection(AuditOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IAuditSettings, AuditSettings>();
        services.AddScoped<AuditRetentionPurger>();
        services.AddHostedService<AuditRetentionJob>();
    }

    /// <summary>
    /// Chat (ADR-010, ADR-011). The AI client is a plain typed HttpClient: NO retry, circuit-breaker or total-timeout handler, because
    /// a retry after streaming has started would repeat words the user has already read. The connection attempt, the silence between
    /// events and the size, event count and duration of one turn are bounded by the client itself (see <see cref="AiServiceOptions"/>).
    /// </summary>
    private static void AddChat(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<AiServiceOptions>, AiServiceOptionsValidator>();
        services.AddOptions<AiServiceOptions>().Bind(configuration.GetSection(AiServiceOptions.SectionName)).ValidateOnStart();

        services.AddSingleton<IValidateOptions<ChatOptions>, ChatOptionsValidator>();
        services.AddOptions<ChatOptions>().Bind(configuration.GetSection(ChatOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IChatSettings, ChatSettings>();

        services.AddScoped<IDocumentCatalog, DocumentCatalog>();
        services
            .AddHttpClient<IAiChatClient, HttpAiChatClient>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<AiServiceOptions>>().Value;
                client.BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/");
                client.Timeout = Timeout.InfiniteTimeSpan; // an answer can be long; silence is bounded by the client itself
            })
            .ConfigurePrimaryHttpMessageHandler(provider => new SocketsHttpHandler
            {
                ConnectTimeout = provider.GetRequiredService<IOptions<AiServiceOptions>>().Value.ConnectTimeout,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = System.Net.DecompressionMethods.None, // an event must reach us the moment it is sent
            })
            .RedactLoggedHeaders([HttpAiChatClient.ApiKeyHeader]);
    }

    /// <summary>
    /// Tools (M6, spec 5.2): the context-token key and limits (the API refuses to start without a good key), the token service, the per-token
    /// call counter, and the contracts the five tools read through. The tool endpoint itself is in the Api project.
    /// </summary>
    private static void AddTools(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<ToolsOptions>, ToolsOptionsValidator>();
        services.AddOptions<ToolsOptions>()
            .Bind(configuration.GetSection(ToolsOptions.SectionName))
            .Configure(options =>
            {
                // One secret, one place: the two keys the context-token key must differ from are read from where they live.
                options.InternalApiKey = configuration["AiService:InternalApiKey"] ?? string.Empty;
                options.AccessTokenKey = configuration["Jwt:SigningKey"] ?? string.Empty;
            })
            .ValidateOnStart();
        services.AddSingleton<IToolSettings, ToolSettings>();
        services.AddSingleton<IContextTokens, ContextTokenService>();
        services.AddSingleton<IToolCallLimiter, InMemoryToolCallLimiter>();

        services.AddScoped<IChatOwnership, ChatOwnership>();
        services.AddScoped<IReadableDocuments, ReadableDocuments>();
    }

    /// <summary>
    /// Documents and ingestion (ADR-007, ADR-008). Whether the broker and the background jobs run is decided when they start,
    /// not here: configuration is read lazily so a test host's settings, applied after Program.cs, are honoured.
    /// </summary>
    private static void AddDocuments(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<DocumentOptions>, DocumentOptionsValidator>();
        services.AddOptions<DocumentOptions>().Bind(configuration.GetSection(DocumentOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<StorageOptions>, StorageOptionsValidator>();
        services.AddOptions<StorageOptions>().Bind(configuration.GetSection(StorageOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<RabbitMqOptions>, RabbitMqOptionsValidator>();
        services.AddOptions<RabbitMqOptions>().Bind(configuration.GetSection(RabbitMqOptions.SectionName)).ValidateOnStart();

        services.AddSingleton<IDocumentSettings, DocumentSettings>();
        services.AddSingleton<IFileStorage, LocalFileStorage>();
        services.AddScoped<IIngestionResultService, IngestionResultService>();
        services.AddScoped<IDocumentFolderLookup, DocumentFolderLookup>();
        services.AddScoped<OutboxDispatchService>();
        services.AddScoped<StuckDocumentSweeper>();
        services.AddScoped<OutboxPurger>();

        services.AddSingleton<RabbitMqConnection>();
        services.AddSingleton<RabbitMqPublisher>();
        services.AddSingleton<IMessagePublisher>(provider =>
            provider.GetRequiredService<IOptions<RabbitMqOptions>>().Value.Enabled
                ? provider.GetRequiredService<RabbitMqPublisher>()
                : new DisabledMessagePublisher());

        services.AddHostedService<IngestionStatusConsumer>();
        services.AddHostedService<OutboxDispatcherJob>();
        services.AddHostedService<StuckDocumentSweeperJob>();
    }
}
