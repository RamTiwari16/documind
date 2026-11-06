using System.Security.Claims;
using System.Text;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace DocuMind.Api.Security;

internal static class BearerSetup
{
    public static IServiceCollection AddBearerAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearer>();
        return services;
    }

    public static IServiceCollection AddAuthorizationPolicies(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder()
            // Default-deny: an endpoint is closed to anonymous callers unless it says AllowAnonymous. (As in the AI service.)
            .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Policies.RequireAdmin, policy => policy.RequireRole(RoleNames.Admin))
            .AddPolicy(Policies.CanReadFolder, policy => policy.AddRequirements(new FolderAccessRequirement(FolderAccessLevel.Read)))
            .AddPolicy(Policies.CanWriteFolder, policy => policy.AddRequirements(new FolderAccessRequirement(FolderAccessLevel.Write)));

        return services;
    }

    private sealed class ConfigureJwtBearer(IOptions<JwtOptions> jwt) : IConfigureNamedOptions<JwtBearerOptions>
    {
        public void Configure(JwtBearerOptions options) => Configure(JwtBearerDefaults.AuthenticationScheme, options);

        public void Configure(string? name, JwtBearerOptions options)
        {
            if (name != JwtBearerDefaults.AuthenticationScheme)
            {
                return;
            }

            var settings = jwt.Value;

            // Keep claim names exactly as issued ("sub", "role"), not remapped to long WS-* URIs.
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = settings.Issuer,
                ValidateAudience = true,
                ValidAudience = settings.Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.SigningKey)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256], // never "none", never an algorithm the token chooses
                ClockSkew = TimeSpan.FromSeconds(30),
                NameClaimType = JwtAccessTokenService.NameClaim,
                RoleClaimType = JwtAccessTokenService.RoleClaim,
            };

            options.Events = new JwtBearerEvents
            {
                // A valid signature is not enough: the token must still belong to the user's CURRENT security stamp,
                // so a role change or ended session takes effect now rather than when the token expires (ADR-002).
                OnTokenValidated = async context =>
                {
                    var principal = context.Principal;
                    var validator = context.HttpContext.RequestServices.GetRequiredService<ISessionValidator>();

                    // The read stays cancellable, so a client that goes away frees its database connection at once (an abandoned
                    // check that cannot be cancelled keeps its pooled connection until the read finishes, and during a database stall
                    // a burst of abandoned requests drains the pool). But the cancellation must not escape this event: an exception
                    // inside the JwtBearer handler is logged by JwtBearer at Error before any exception handler can call it a client
                    // abort, so any signed-in user could write Error lines at will by closing connections. It is caught here, and
                    // only when the request really was aborted and the exception really is a cancellation; nobody reads the answer.
                    bool stillValid;
                    try
                    {
                        stillValid =
                            Guid.TryParse(principal?.FindFirstValue("sub"), out var userId) &&
                            principal?.FindFirstValue(JwtAccessTokenService.SecurityStampClaim) is { Length: > 0 } stamp &&
                            await validator.IsCurrentAsync(userId, stamp, context.HttpContext.RequestAborted);
                    }
                    catch (Exception exception) when (context.HttpContext.RequestAborted.IsCancellationRequested
                                                      && DbCancellation.IsClientCancellation(exception))
                    {
                        stillValid = false;
                    }

                    if (!stillValid)
                    {
                        context.Fail("The session has ended.");
                    }
                },
            };
        }
    }
}
