using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocuMind.Api.Http;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Tools;
using DocuMind.Domain.Contracts.Tools;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Tools;

/// <summary>
/// The door the AI service calls back through to use a tool (spec 4.7, 5.2, M6 plan). It is NOT part of the public API: hidden from the API
/// explorer (so never in the OpenAPI file), authenticated by its own scheme only (the internal key plus a context token, never a user's
/// bearer token), and not proxied by nginx. A thin adapter like every controller: the body becomes one command, the use case decides, and
/// the answer is mapped by the error's code:
/// <c>200 { "status": "ok", "result": ... }</c>, 401 (the authentication), <c>403 tool_not_allowed</c>, <c>422 invalid_arguments</c>,
/// <c>429 tool_call_limit</c>, <c>504 tool_timeout</c>.
/// </summary>
[Route("internal/tools")]
[Authorize(AuthenticationSchemes = ToolContextDefaults.Scheme)]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class InternalToolsController : ApiControllerBase
{
    // Absent values are left out, so "not found" is exactly { "found": false }.
    private static readonly JsonSerializerOptions ResultOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonDocumentOptions BodyOptions = new() { MaxDepth = 8 };

    /// <summary>
    /// Runs one tool. The body is at most 4 KB (<see cref="ToolLimits.MaxArgumentBytes"/>) and is <c>{ "arguments": { ... } }</c>; a body with
    /// anything else, or that is not JSON, is an <c>invalid_arguments</c> like bad arguments are. The tool name is never trusted: the AI
    /// service's URL path is only looked up in the catalog.
    /// </summary>
    [HttpPost("{name}", Name = "ExecuteTool")]
    [RequestSizeLimit(ToolLimits.MaxArgumentBytes)]
    public async Task<IActionResult> ExecuteAsync(
        string name,
        [FromServices] ICommandHandler<ExecuteToolCommand, ToolResponse> handler,
        CancellationToken cancellationToken)
    {
        var arguments = await ReadArgumentsAsync(cancellationToken);
        if (arguments.TooLarge)
        {
            return ProblemMapping.Problem(StatusCodes.Status413PayloadTooLarge, "Request too large", "Request.TooLarge", "The request body is too large.").AsActionResult();
        }

        // The claims come from this scheme's own handler (validated token, current database state), never from the request.
        var command = new ExecuteToolCommand(
            name,
            arguments.Value,
            Guid.Parse(User.FindFirst(ToolContextDefaults.ChatClaim)!.Value),
            User.FindFirst(ToolContextDefaults.TokenIdClaim)!.Value,
            DateTimeOffset.FromUnixTimeSeconds(long.Parse(User.FindFirst(ToolContextDefaults.ExpiresClaim)!.Value, CultureInfo.InvariantCulture)),
            // A body that is not the contract is refused as invalid arguments, but it still counts as a call (and is audited) like any other.
            BodyIsValid: arguments.Valid);

        var result = await handler.Handle(command, cancellationToken);

        return result.IsSuccess
            ? new JsonResult(new ToolEnvelope("ok", result.Value.Result), ResultOptions)
            : Failure(result.Error);
    }

    private static IActionResult Failure(DocuMind.Domain.Common.Error error) => error.Code switch
    {
        ToolErrors.NotAllowedCode => ProblemOf(StatusCodes.Status403Forbidden, "Forbidden", error),
        ToolErrors.InvalidArgumentsCode => ProblemOf(StatusCodes.Status422UnprocessableEntity, "Unprocessable", error),
        ToolErrors.CallLimitCode => ProblemOf(StatusCodes.Status429TooManyRequests, "Too many requests", error),
        ToolErrors.TimeoutCode => ProblemOf(StatusCodes.Status504GatewayTimeout, "Gateway timeout", error),
        _ => ProblemFor(error),
    };

    private static IActionResult ProblemOf(int status, string title, DocuMind.Domain.Common.Error error) =>
        ProblemMapping.Problem(status, title, error.Code, error.Description).AsActionResult();

    /// <summary>Reads <c>{ "arguments": ... }</c>. Empty body: no arguments. Anything but that one member, or not JSON: invalid (no text of it is kept).</summary>
    private async Task<(JsonElement? Value, bool Valid, bool TooLarge)> ReadArgumentsAsync(CancellationToken cancellationToken)
    {
        if (Request.ContentLength is 0)
        {
            return (null, true, false);
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(Request.Body, BodyOptions, cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, false, false);
            }

            JsonElement? arguments = null;
            var seen = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (seen || property.Name != "arguments")
                {
                    return (null, false, false); // another member, or the same one twice
                }

                seen = true;
                arguments = property.Value.Clone();
            }

            return (arguments, true, false);
        }
        catch (JsonException)
        {
            return (null, false, false);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, false, true); // a chunked body that went past the limit while it was read
        }
    }
}

/// <summary>The 200 answer: <c>{ "status": "ok", "result": { ... } }</c>.</summary>
public sealed record ToolEnvelope(string Status, object Result);
