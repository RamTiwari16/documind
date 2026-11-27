using DocuMind.Application.Abstractions;
using DocuMind.Domain.Contracts.Tools;
using FluentValidation;

namespace DocuMind.Application.Tools;

public sealed class ExecuteToolCommandValidator : AbstractValidator<ExecuteToolCommand>
{
    public ExecuteToolCommandValidator()
    {
        RuleFor(c => c.ChatId).NotEmpty();
        RuleFor(c => c.TokenId).NotEmpty().MaximumLength(100);
        // The NAME is deliberately not limited here: any name that is not a tool is "not allowed" (403), however long it is.
        RuleFor(c => c.ToolName).NotNull();
    }
}

/// <summary>list_my_folders takes no arguments. It still has a validator, so no tool request can skip the pipeline's second step.</summary>
public sealed class ListMyFoldersToolQueryValidator : AbstractValidator<ListMyFoldersToolQuery>;

public sealed class SearchFilesToolQueryValidator : AbstractValidator<SearchFilesToolQuery>
{
    public SearchFilesToolQueryValidator()
    {
        RuleFor(q => q.NameQuery)
            .NotNull()
            .Must(text => text is not null && text.Trim().Length >= 1 && text.Trim().Length <= ToolLimits.MaxNameQuery)
            .WithMessage($"The name query must have 1 to {ToolLimits.MaxNameQuery} characters.");
    }
}

public sealed class GetDocumentInfoToolQueryValidator : AbstractValidator<GetDocumentInfoToolQuery>
{
    public GetDocumentInfoToolQueryValidator() => RuleFor(q => q.DocumentId).NotEmpty();
}

public sealed class SummarizeDocumentToolQueryValidator : AbstractValidator<SummarizeDocumentToolQuery>
{
    public SummarizeDocumentToolQueryValidator() => RuleFor(q => q.DocumentId).NotEmpty();
}

/// <summary>
/// The range of the audit statistics: at most 90 days, and not backwards or empty. A start date alone runs up to now and an end date alone
/// looks back seven days from it, so the rule is checked on the range the handler will really use (<see cref="GetAuditStatsRange"/>).
/// </summary>
public sealed class GetAuditStatsToolQueryValidator : AbstractValidator<GetAuditStatsToolQuery>
{
    public GetAuditStatsToolQueryValidator(IClock clock)
    {
        RuleFor(q => q.To)
            .Must((query, _) =>
            {
                // A date at the very edge (0001-01-01, 9999-12-31) cannot be looked back from or compared sanely: invalid, never an exception.
                return GetAuditStatsRange.TryResolve(query, clock.UtcNow, out var from, out var to)
                    && to > from
                    && to - from <= TimeSpan.FromDays(ToolLimits.MaxAuditRangeDays);
            })
            .WithMessage($"The range must be after its start and at most {ToolLimits.MaxAuditRangeDays} days long.");
    }
}

internal static class GetAuditStatsRange
{
    /// <summary>
    /// No dates: the last seven days up to now. A start date alone: up to now. An end date alone: seven days back from it. False when that
    /// "seven days back from the end date" does not exist (the end date is within seven days of the smallest date).
    /// </summary>
    public static bool TryResolve(GetAuditStatsToolQuery query, DateTimeOffset now, out DateTimeOffset from, out DateTimeOffset to)
    {
        to = query.To ?? now;
        if (query.From is { } given)
        {
            from = given;
            return true;
        }

        if (to < DateTimeOffset.MinValue.AddDays(ToolLimits.DefaultAuditRangeDays))
        {
            from = default;
            return false;
        }

        from = to.AddDays(-ToolLimits.DefaultAuditRangeDays);
        return true;
    }
}
