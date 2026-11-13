using DocuMind.Application.Abstractions;
using DocuMind.Domain.Chats;
using FluentValidation;

namespace DocuMind.Application.Chats;

internal static class ChatRules
{
    /// <summary>1 to 2,000 characters once trimmed (spec 5.1 step 3). The AI service checks the same after trimming.</summary>
    public static IRuleBuilderOptions<T, string> Question<T>(this IRuleBuilder<T, string> rule) =>
        rule
            .Must(content => !string.IsNullOrWhiteSpace(content)).WithMessage("The message must not be empty.")
            .Must(content => content is null || content.Trim().Length <= ChatLimits.MaxQuestionLength)
            .WithMessage($"The message can have at most {ChatLimits.MaxQuestionLength} characters.");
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
    }
}
