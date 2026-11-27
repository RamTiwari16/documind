using System.Globalization;
using System.Text;
using DocuMind.Application.Abstractions;
using DocuMind.Domain.Chats;
using FluentValidation;

namespace DocuMind.Application.Chats;

internal static class ChatRules
{
    /// <summary>1 to 2,000 characters once trimmed (spec 5.1 step 3). The AI service checks the same after trimming.</summary>
    public static IRuleBuilderOptions<T, string> Question<T>(this IRuleBuilder<T, string> rule) =>
        rule
            .Must(content => !IsBlank(content)).WithMessage("The message must not be empty.")
            .Must(content => content is null || content.Trim().Length <= ChatLimits.MaxQuestionLength)
            .WithMessage($"The message can have at most {ChatLimits.MaxQuestionLength} characters.");

    /// <summary>
    /// Empty once white space AND invisible characters are taken away. The AI service strips invisible characters (zero-width,
    /// bidi controls, the tag block, filler letters) before it looks at a question; a message made only of them would pass a
    /// white-space check here and then be refused there, as a 502 for something that is the caller's mistake.
    /// </summary>
    private static bool IsBlank(string? content) =>
        string.IsNullOrEmpty(content) || content.EnumerateRunes().All(rune => Rune.IsWhiteSpace(rune) || IsInvisible(rune));

    private static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control or UnicodeCategory.PrivateUse
            or UnicodeCategory.Surrogate
        || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x180E or 0x2800 or 0x3164 or 0xFFA0
        || rune.Value is (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);
}

public sealed class CreateChatCommandValidator : AbstractValidator<CreateChatCommand>
{
    public CreateChatCommandValidator() => RuleFor(c => c.Title).MaximumLength(Chat.MaxTitleLength);
}

public sealed class ListMyChatsQueryValidator : AbstractValidator<ListMyChatsQuery>
{
    public ListMyChatsQueryValidator()
    {
        RuleFor(q => q.Page).InclusiveBetween(1, Paging.MaxPage);
        RuleFor(q => q.PageSize).InclusiveBetween(1, Paging.MaxPageSize);
    }
}

public sealed class GetChatMessagesQueryValidator : AbstractValidator<GetChatMessagesQuery>
{
    public GetChatMessagesQueryValidator()
    {
        RuleFor(q => q.ChatId).NotEmpty();
        RuleFor(q => q.Page).InclusiveBetween(1, Paging.MaxPage);
        RuleFor(q => q.PageSize).InclusiveBetween(1, Paging.MaxPageSize);
    }
}

public sealed class DeleteChatCommandValidator : AbstractValidator<DeleteChatCommand>
{
    public DeleteChatCommandValidator() => RuleFor(c => c.ChatId).NotEmpty();
}

public sealed class StartChatTurnCommandValidator : AbstractValidator<StartChatTurnCommand>
{
    public StartChatTurnCommandValidator()
    {
        RuleFor(c => c.ChatId).NotEmpty();
        RuleFor(c => c.Content).Question();
    }
}

public sealed class SendChatMessageRequestValidator : AbstractValidator<SendChatMessageRequest>
{
    public SendChatMessageRequestValidator()
    {
        RuleFor(r => r.ChatId).NotEmpty();
        RuleFor(r => r.Content).Question();
    }
}

public sealed class CompleteChatTurnCommandValidator : AbstractValidator<CompleteChatTurnCommand>
{
    public CompleteChatTurnCommandValidator()
    {
        RuleFor(c => c.ChatId).NotEmpty();
        RuleFor(c => c.Outcome).IsInEnum();
        RuleFor(c => c.AnswerText).MaximumLength(ChatLimits.MaxAnswerLength);
        RuleFor(c => c.Citations).NotNull().Must(citations => citations is null || citations.Count <= ChatLimits.MaxCitations);
        RuleFor(c => c.GuardrailFlags).NotNull();

        // The AI service's wishes are bounded here as well (null means "none"). A memory may be longer than a memory can be (the memory
        // rules flag it as not saved); what is refused outright is text no reader of the stream would pass on.
        RuleFor(c => c.MemoryText).MaximumLength(ChatLimits.MaxMemoryEventLength);
        RuleFor(c => c.Summary).MaximumLength(Chat.MaxSummaryLength);
        RuleFor(c => c.SummaryCoversMessages).GreaterThanOrEqualTo(0);
        RuleFor(c => c.SummaryBase).GreaterThanOrEqualTo(0).When(c => c.SummaryBase is not null);
        RuleFor(c => c.SkippedMessages).GreaterThanOrEqualTo(0);
        RuleFor(c => c.ToolCallsJson).MaximumLength(ChatLimits.MaxToolCallsJsonLength);
    }
}
