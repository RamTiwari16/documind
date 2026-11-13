namespace DocuMind.Domain.Common;

public enum ErrorType
{
    Failure,
    Validation,
    NotFound,
    Conflict,
    Unauthorized,
    Forbidden,
    PayloadTooLarge,

    /// <summary>A service this one depends on failed (the AI service): HTTP 502.</summary>
    BadGateway,
}

public sealed record Error(string Code, string Description, ErrorType Type)
{
    public static readonly Error None = new(string.Empty, string.Empty, ErrorType.Failure);

    /// <summary>Per-field messages for validation errors (field name to messages); null for every other error.</summary>
    public IReadOnlyDictionary<string, string[]>? FieldErrors { get; init; }

    public static Error Failure(string code, string description) => new(code, description, ErrorType.Failure);

    public static Error Validation(string code, string description, IReadOnlyDictionary<string, string[]>? fieldErrors = null) =>
        new(code, description, ErrorType.Validation) { FieldErrors = fieldErrors };

    public static Error NotFound(string code, string description) => new(code, description, ErrorType.NotFound);

    public static Error Conflict(string code, string description) => new(code, description, ErrorType.Conflict);

    public static Error Unauthorized(string code, string description) => new(code, description, ErrorType.Unauthorized);

    public static Error Forbidden(string code, string description) => new(code, description, ErrorType.Forbidden);

    public static Error PayloadTooLarge(string code, string description) => new(code, description, ErrorType.PayloadTooLarge);

    public static Error BadGateway(string code, string description) => new(code, description, ErrorType.BadGateway);
}
