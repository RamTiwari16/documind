using DocuMind.Infrastructure.Documents;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.Documents;

/// <summary>
/// Marks an action that accepts the large upload body. The limit itself is configuration (<c>Documents:MaxUploadBytes</c>), so an
/// attribute argument (a compile-time constant, like <c>[RequestSizeLimit]</c> takes) cannot carry it: <see cref="UploadSizeLimitConvention"/>
/// turns this marker into request-size metadata at start-up, and <c>RequestBodyLimitMiddleware</c> honours that metadata.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class UploadSizeLimitAttribute : Attribute;

internal static class UploadSizeLimitRegistration
{
    /// <summary>Multipart framing (boundaries, part headers, the other form fields) on top of the largest file.</summary>
    private const long MultipartOverheadBytes = 1024 * 1024;

    public static IServiceCollection AddUploadSizeLimit(this IServiceCollection services)
    {
        services.AddOptions<MvcOptions>().Configure<IOptions<DocumentOptions>>((mvc, documents) =>
            mvc.Conventions.Add(new UploadSizeLimitConvention(documents.Value.MaxUploadBytes + MultipartOverheadBytes)));
        return services;
    }
}

internal sealed class UploadSizeLimitConvention(long maxBytes) : IActionModelConvention
{
    public void Apply(ActionModel action)
    {
        if (!action.Attributes.OfType<UploadSizeLimitAttribute>().Any())
        {
            return;
        }

        var metadata = new RequestSizeLimitMetadata(maxBytes);
        foreach (var selector in action.Selectors)
        {
            selector.EndpointMetadata.Add(metadata);
        }
    }

    private sealed class RequestSizeLimitMetadata(long maxBytes) : IRequestSizeLimitMetadata
    {
        public long? MaxRequestBodySize { get; } = maxBytes;
    }
}

/// <summary>
/// Keeps MVC's form value providers out of an action that reads the multipart body itself. They would parse the whole form before
/// the action runs and turn a malformed or oversized body into a generic model-state error; the action maps each failure (413, 408,
/// 400 <c>Document.UploadUnreadable</c>) on its own. It only removes factories, so its place among the other resource filters does not matter.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DisableFormValueModelBindingAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        context.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
