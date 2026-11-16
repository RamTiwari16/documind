using DocuMind.Domain.Common;
using Microsoft.AspNetCore.Mvc;

namespace DocuMind.Api.Http;

/// <summary>Turns a use-case <see cref="Error"/> into an RFC 9457 ProblemDetails response. The only place that maps error types to status codes.</summary>
internal static class ProblemMapping
{
    public static IResult ToProblem(this Error error)
    {
        var problem = error.Type switch
        {
            ErrorType.Validation => ValidationProblem(error),
            ErrorType.NotFound => New(StatusCodes.Status404NotFound, "Not found", error),
            ErrorType.Conflict => New(StatusCodes.Status409Conflict, "Conflict", error),
            ErrorType.Unauthorized => New(StatusCodes.Status401Unauthorized, "Unauthorized", error),
            ErrorType.Forbidden => New(StatusCodes.Status403Forbidden, "Forbidden", error),
            ErrorType.PayloadTooLarge => New(StatusCodes.Status413PayloadTooLarge, "Request too large", error),
            ErrorType.BadGateway => New(StatusCodes.Status502BadGateway, "Bad gateway", error),
            _ => New(StatusCodes.Status500InternalServerError, "Unexpected failure", error),
        };

        return Results.Problem(problem);
    }

    /// <summary>
    /// Lets a controller or an MVC filter answer with one of the <see cref="IResult"/> problems above. The body is written by the
    /// very same code as for middleware (ProblemDetails service, correlation id), so every error looks alike wherever it came from.
    /// </summary>
    public static IActionResult AsActionResult(this IResult result) => new ResultActionResult(result);

    public static IResult Problem(int status, string title, string code, string detail) =>
        Results.Problem(new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Extensions = { ["code"] = code },
        });

    private static ProblemDetails New(int status, string title, Error error) =>
        new()
        {
            Status = status,
            Title = title,
            Detail = error.Description,
            Extensions = { ["code"] = error.Code },
        };

    private static ProblemDetails ValidationProblem(Error error)
    {
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "One or more validation errors occurred.",
            Detail = error.Description,
            Extensions = { ["code"] = error.Code },
        };

        if (error.FieldErrors is { Count: > 0 })
        {
            // JSON clients use camelCase field names.
            problem.Extensions["errors"] = error.FieldErrors.ToDictionary(
                pair => char.ToLowerInvariant(pair.Key[0]) + pair.Key[1..],
                pair => pair.Value);
        }

        return problem;
    }
}

/// <summary>Runs an <see cref="IResult"/> as an MVC action result.</summary>
internal sealed class ResultActionResult(IResult result) : IActionResult
{
    public IResult Result { get; } = result;

    public Task ExecuteResultAsync(ActionContext context) => Result.ExecuteAsync(context.HttpContext);
}
