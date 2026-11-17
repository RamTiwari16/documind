namespace DocuMind.Api.Http;

/// <summary>
/// The shape of every error body (RFC 9457 ProblemDetails plus the two extensions this API adds). It exists so the OpenAPI document can
/// describe errors: the bodies themselves are written by <see cref="ProblemMapping"/> and the ProblemDetails service. Properties, not a
/// positional record, because every field but the status may be absent (a 500 has no code, only validation has errors).
/// </summary>
public sealed class ApiProblem
{
    public string? Type { get; init; }

    public string? Title { get; init; }

    public int? Status { get; init; }

    public string? Detail { get; init; }

    public string? Instance { get; init; }

    /// <summary>A stable machine-readable code such as <c>Auth.RefreshConflict</c>. The client switches on this, never on the text.</summary>
    public string? Code { get; init; }

    /// <summary>The id to quote when reporting a problem; also in the <c>X-Correlation-Id</c> response header.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Validation only: field name (camelCase) to messages.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Errors { get; init; }
}
