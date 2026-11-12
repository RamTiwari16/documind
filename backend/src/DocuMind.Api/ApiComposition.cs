using DocuMind.Api.Audit;
using DocuMind.Api.Documents;
using DocuMind.Api.Folders;
using DocuMind.Api.Http;
using DocuMind.Api.Identity;
using DocuMind.Api.Security;
using DocuMind.Application.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Serilog;

namespace DocuMind.Api;

/// <summary>Wiring for the HTTP layer, kept out of Program.cs so the order of the pipeline reads in one place.</summary>
public static class ApiComposition
{
    private const string CorsPolicy = "spa";

    public static IServiceCollection AddApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUser, CurrentUser>();
        services.AddScoped<ICorrelationContext, CorrelationContext>();

        services.ConfigureHttpJsonOptions(options =>
        {
            // Enums travel as their exact names ("Admin", "Write"): no numbers, no comma-separated lists (see StrictEnumConverter).
            options.SerializerOptions.Converters.Add(new StrictEnumConverterFactory());
        });

        // Every error body is ProblemDetails. Unexpected exceptions never carry exception text to the client.
        services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
            {
                context.ProblemDetails.Extensions["correlationId"] = context.HttpContext.Items[CorrelationIdMiddleware.ItemKey];
                context.ProblemDetails.Extensions.Remove("exception");
                if (context.ProblemDetails.Status == StatusCodes.Status500InternalServerError)
                {
                    context.ProblemDetails.Title = "An unexpected error occurred.";
                    context.ProblemDetails.Detail = null;
                }
            };
        });

        services.AddExceptionHandler<ClientAbortedExceptionHandler>();
        services.AddExceptionHandler<ConflictExceptionHandler>();

        services.AddBearerAuthentication();
        services.AddAuthorizationPolicies();
        services.AddScoped<IAuthorizationHandler, FolderPermissionHandler>();

        services.AddSingleton<IValidateOptions<SecurityOptions>, SecurityOptionsValidator>();
        services.AddOptions<SecurityOptions>().Bind(configuration.GetSection(SecurityOptions.SectionName)).ValidateOnStart();
        services.AddCors();
        services.AddOptions<CorsOptions>().Configure<IOptions<SecurityOptions>>((cors, security) => cors.AddPolicy(CorsPolicy, policy => policy
            .WithOrigins(security.Value.AllowedOrigins)
            .WithMethods("GET", "POST", "PUT", "DELETE")
            .WithHeaders("Authorization", "Content-Type", CorrelationIdMiddleware.HeaderName)
            .WithExposedHeaders(CorrelationIdMiddleware.HeaderName)
            .AllowCredentials()));

        services.AddApiRateLimiting();
        services.AddSingleton<UploadRateLimiter>();
        services.AddSingleton<UploadRateLimitFilter>();

        ConfigureForwardedHeaders(services);

        services.AddHealthChecks();

        services.AddSingleton<IEndpointModule, AuthEndpoints>();
        services.AddSingleton<IEndpointModule, AdminUserEndpoints>();
        services.AddSingleton<IEndpointModule, FolderEndpoints>();
        services.AddSingleton<IEndpointModule, DocumentEndpoints>();
        services.AddSingleton<IEndpointModule, AuditEndpoints>();

        return services;
    }

    public static WebApplication UseApi(this WebApplication app)
    {
        // Honoured only when ForwardedHeaders:TrustedNetworks is configured (see below); otherwise a no-op.
        app.UseForwardedHeaders();

        app.UseMiddleware<CorrelationIdMiddleware>();
        // The host's own logger, not Serilog's process-wide static one: with several app instances in a process (tests) the
        // static logger belongs to whichever configured it last.
        app.UseSerilogRequestLogging(options => options.Logger = app.Services.GetService<Serilog.ILogger>());
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseMiddleware<RequestBodyLimitMiddleware>();
        app.UseCors(CorsPolicy);
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapHealthChecks("/health").AllowAnonymous();
        foreach (var module in app.Services.GetServices<IEndpointModule>())
        {
            module.Map(app);
        }

        return app;
    }

    /// <summary>
    /// X-Forwarded-For / -Proto are believed only from the listed networks (nginx on the Docker network). With no list,
    /// nothing is trusted, so a client cannot spoof its address to dodge the rate limit. X-Forwarded-Host is never used.
    /// </summary>
    private static void ConfigureForwardedHeaders(IServiceCollection services)
    {
        services.AddOptions<ForwardedHeadersOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            var trusted = configuration.GetSection("ForwardedHeaders:TrustedNetworks").Get<string[]>() ?? [];

            options.ForwardedHeaders = trusted.Length > 0 ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto : ForwardedHeaders.None;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var network in trusted)
            {
                options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
            }
        });
    }
}
