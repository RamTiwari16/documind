using DocuMind.Application.Abstractions;
using DocuMind.Application.Audit;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Contracts.Folders;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.Folders;
using DocuMind.Application.Identity;
using DocuMind.Infrastructure.Common;
using DocuMind.Infrastructure.Identity;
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

        services.AddScoped<DemoDataSeeder>();
        services.AddSingleton<DatabaseInitializer>();
        services.AddHostedService<DatabaseInitializerHostedService>();

        return services;
    }
}
