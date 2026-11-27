using DocuMind.Domain.Common;

namespace DocuMind.Application.Tools;

/// <summary>The settings of the tool endpoint (<c>Tools:*</c>).</summary>
public interface IToolSettings
{
    /// <summary>
    /// The shared secret of the internal API (<c>X-Internal-Api-Key</c>): the same one the API sends to the AI service, which sends it back to
    /// prove that it is the AI service. A secret: never logged, never echoed.
    /// </summary>
    string InternalApiKey { get; }

    /// <summary>The most calls one context token may make (<c>Tools:MaxCallsPerToken</c>, default 5).</summary>
    int MaxCallsPerToken { get; }

    /// <summary>How long one tool may run (default and maximum 10 seconds).</summary>
    TimeSpan ToolTimeout { get; }
}

/// <summary>Counts the calls of each context token, so a replayed token is bounded (the token itself only lives two minutes).</summary>
public interface IToolCallLimiter
{
    /// <summary>Counts one call of the token. False when the token has used up its calls (or, failing closed, when far too many tokens are being tracked).</summary>
    bool TryAcquire(string tokenId, DateTimeOffset tokenExpiresAt);
}

/// <summary>The answers of the tool endpoint. The codes are the contract with the AI service (spec 4.7, M6 plan).</summary>
public static class ToolErrors
{
    public const string NotAllowedCode = "tool_not_allowed";
    public const string InvalidArgumentsCode = "invalid_arguments";
    public const string CallLimitCode = "tool_call_limit";
    public const string TimeoutCode = "tool_timeout";

    /// <summary>For an unknown tool and for a tool the caller's role does not have alike.</summary>
    public static readonly Error NotAllowed = Error.Forbidden(NotAllowedCode, "This tool is not available.");

    public static readonly Error InvalidArguments = Error.Validation(InvalidArgumentsCode, "The arguments of the tool are not valid.");

    public static readonly Error CallLimit = Error.Failure(CallLimitCode, "This token has made as many tool calls as it may.");

    public static readonly Error Timeout = Error.Failure(TimeoutCode, "The tool took too long.");
}
