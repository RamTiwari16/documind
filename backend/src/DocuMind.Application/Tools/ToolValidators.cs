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
                var (from, to) = GetAuditStatsRange.Resolve(query, clock.UtcNow);
                return to > from && to - from <= TimeSpan.FromDays(ToolLimits.MaxAuditRangeDays);
            })
            .WithMessage($"The range must be after its start and at most {ToolLimits.MaxAuditRangeDays} days long.");
    }
}

internal static class GetAuditStatsRange
{
    /// <summary>No dates: the last seven days up to now. A start date alone: up to now. An end date alone: seven days back from it.</summary>
    public static (DateTimeOffset From, DateTimeOffset To) Resolve(GetAuditStatsToolQuery query, DateTimeOffset now)
    {
        var to = query.To ?? now;
        var from = query.From ?? to.AddDays(-ToolLimits.DefaultAuditRangeDays);
        return (from, to);
    }
}
