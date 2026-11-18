using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

namespace DocuMind.Api.Http;

/// <summary>
/// The API contract (ADR-015): an OpenAPI document and the Scalar UI, mapped **only** when <c>OpenApi:Enabled=true</c> (Development and the
/// test host). Off by default, so a production deployment stays default-deny and does not describe itself to anonymous callers. The
/// Angular client is generated from the committed snapshot of this document (<c>backend/openapi/documind.v1.json</c>).
/// </summary>
internal static class OpenApiSetup
{
    public const string DocumentName = "v1";
    private const string BearerScheme = "Bearer";
    private const string ProblemSchema = nameof(ApiProblem);

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue<bool>("OpenApi:Enabled");

    /// <summary>
    /// Registers the generator unconditionally: that only adds services and exposes nothing. The switch is read where the routes are
    /// mapped, because settings added by a host builder (the test host's, for one) reach the configuration only when the host is built.
    /// </summary>
    public static IServiceCollection AddOpenApiContract(this IServiceCollection services)
    {
        services.AddOpenApi(DocumentName, options =>
        {
            options.AddDocumentTransformer(async (document, context, cancellationToken) =>
            {
                document.Info = new OpenApiInfo { Title = "DocuMind API", Version = "1.0.0" };
                // Paths already start with /api, and the document must not depend on the host it was read from.
                document.Servers = [];
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    [BearerScheme] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                        BearerFormat = "JWT",
                        Description = "The 15-minute access token from POST /api/auth/login or /api/auth/refresh.",
                    },
                };

                // Registered once as a component, so every operation points at it instead of repeating it.
                document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
                document.Components.Schemas[ProblemSchema] =
                    await context.GetOrCreateSchemaAsync(typeof(ApiProblem), parameterDescription: null, cancellationToken);
            });

            options.AddOperationTransformer((operation, context, _) =>
            {
                // Every failure, whatever its status, has the same body (ProblemMapping): one `default` response says so once.
                operation.Responses ??= [];
                operation.Responses["default"] = new OpenApiResponse
                {
                    Description = "An error. The body is ProblemDetails; switch on `code`, not on the text.",
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        ["application/problem+json"] = new OpenApiMediaType { Schema = new OpenApiSchemaReference(ProblemSchema, context.Document) },
                    },
                };

                // The success body is JSON. The generator also lists text/plain and text/json for every typed action (the formatters
                // MVC has registered); they would only make the generated client ask for the same body three times.
                foreach (var response in operation.Responses.Values)
                {
                    if (response.Content is { } content && content.ContainsKey("application/json"))
                    {
                        content.Remove("text/plain");
                        content.Remove("text/json");
                    }
                }

                // The API is default-deny (fallback policy): every endpoint needs the token unless it says [AllowAnonymous].
                var anonymous = context.Description.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any();
                if (!anonymous)
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(BearerScheme, context.Document)] = [] });
                }

                // The controller reads the form itself (streamed, size-capped), so the generator sees no body parameter.
                if (operation.OperationId == "UploadDocument")
                {
                    operation.RequestBody = new OpenApiRequestBody
                    {
                        Required = true,
                        Description = "Exactly one PDF file (spec 7: at most 20 MB).",
                        Content = new Dictionary<string, OpenApiMediaType>
                        {
                            ["multipart/form-data"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    Required = new HashSet<string> { "file" },
                                    Properties = new Dictionary<string, IOpenApiSchema>
                                    {
                                        ["file"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" },
                                    },
                                },
                            },
                        },
                    };
                }

                return Task.CompletedTask;
            });

            options.AddSchemaTransformer((schema, context, _) =>
            {
                // System.Text.Json reads a number from a string, so the generator says "integer or string" (with a pattern) for every
                // number, and the generated client would type each of them `number | string`. The API writes numbers as numbers.
                if (schema.Type is { } type && (type.HasFlag(JsonSchemaType.Integer) || type.HasFlag(JsonSchemaType.Number)))
                {
                    schema.Type = type & ~JsonSchemaType.String;
                    schema.Pattern = null;
                }

                // Enums travel as their names (StrictEnumConverter), which the generator cannot see through a custom converter.
                // The generator hands an enum with a custom converter to the transformer only as a property's schema, never as a type.
                var clrType = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
                if (clrType.IsEnum)
                {
                    schema.Type = JsonSchemaType.String;
                    schema.Format = null;
                    schema.Enum = Enum.GetNames(clrType).Select(name => (JsonNode)JsonValue.Create(name)!).ToList();
                }

                return Task.CompletedTask;
            });
        });
        return services;
    }

    public static WebApplication MapOpenApiContract(this WebApplication app)
    {
        if (!IsEnabled(app.Configuration))
        {
            return app;
        }

        // The only two anonymous routes this switch adds. Everything else stays behind the fallback policy.
        app.MapOpenApi().AllowAnonymous();
        // The UI's default web fonts come from a CDN; the page is for developers and should not call out.
        app.MapScalarApiReference(options => options.AddDocument(DocumentName).DisableDefaultFonts()).AllowAnonymous();
        return app;
    }
}
