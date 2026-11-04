using DocuMind.Domain.Common;

namespace DocuMind.Application.Abstractions;

/// <summary>Errors every module shares.</summary>
public static class CommonErrors
{
    public static readonly Error NotSignedIn = Error.Unauthorized("Auth.NotSignedIn", "Authentication is required.");

    public static readonly Error Forbidden = Error.Forbidden("Auth.Forbidden", "You do not have permission to do this.");
}
