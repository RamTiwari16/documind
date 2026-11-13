using DocuMind.Application.Abstractions;
using DocuMind.Application.Audit;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Documents;
using DocuMind.Application.Folders;
using DocuMind.Application.Identity;
using DocuMind.Infrastructure.Common;
using DocuMind.Infrastructure.Documents;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Messaging;
using DocuMind.Infrastructure.Persistence;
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

        AddDocuments(services, configuration);

        services.AddScoped<DemoDataSeeder>();
        services.AddSingleton<DatabaseInitializer>();
        services.AddHostedService<DatabaseInitializerHostedService>();

        return services;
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
