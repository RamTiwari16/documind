using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>Acceptance criteria C11 (private chats), C12 (the question is saved first) and C13 (what the AI service is sent).</summary>
public class StartChatTurnTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly ChatWorld _w = new();

    private Task<Result<ChatTurn>> Start(Guid chatId, string content = "What is the notice period?") =>
        _w.Start().Handle(new StartChatTurnCommand(chatId, content), CancellationToken.None);

    [Fact]
    public async Task The_question_is_saved_as_a_user_message_before_the_turn_is_handed_over()
    {
        var chat = _w.AddChat();

        var result = await Start(chat.Id, "  What is the notice period?  ");

        result.IsSuccess.ShouldBeTrue();
        var saved = _w.Db.ChatMessages.ShouldHaveSingleItem();
        saved.Role.ShouldBe(ChatRole.User);
        saved.Content.ShouldBe("What is the notice period?");
        saved.ChatId.ShouldBe(chat.Id);
        saved.CreatedAt.ShouldBe(_w.Clock.UtcNow);
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task The_request_context_has_the_question_the_chat_the_correlation_id_and_the_user()
    {
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.ChatId.ShouldBe(chat.Id);
        request.CorrelationId.ShouldBe("corr-7");
        request.Question.ShouldBe("What is the notice period?");
        request.User.ShouldBe(new AiChatUser(_w.UserId, "Asha Rao", "Viewer", "Compliance", "en"));
    }

    [Fact]
    public async Task Without_a_correlation_id_the_turn_still_gets_one()
    {
        var chat = _w.AddChat();

        var result = await _w.Start(correlationId: null).Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None);

        result.Value.Request.CorrelationId.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Only_the_folders_the_caller_may_read_are_sent()
    {
        _w.Folders.GetReadableFolderIdsAsync(_w.UserId, Role.Viewer, Arg.Any<CancellationToken>()).Returns([_w.FolderA, _w.FolderB]);
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.AllowedFolderIds.ShouldBe([_w.FolderA, _w.FolderB], ignoreOrder: true);
    }

    [Fact]
    public async Task A_caller_who_can_read_nothing_sends_an_empty_list_never_everything()
    {
        _w.Folders.GetReadableFolderIdsAsync(_w.UserId, Role.Viewer, Arg.Any<CancellationToken>()).Returns([]);
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.AllowedFolderIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_folders_come_from_the_role_of_the_caller()
    {
        var admin = new ChatWorld(Role.Admin);
        admin.Folders.GetReadableFolderIdsAsync(admin.UserId, Role.Admin, Arg.Any<CancellationToken>()).Returns([admin.FolderA, admin.FolderB]);
        var chat = admin.AddChat();

        var request = (await admin.Start().Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None)).Value.Request;

        request.User.Role.ShouldBe("Admin");
        request.AllowedFolderIds.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_user_who_can_read_more_than_the_AI_service_accepts_gets_the_first_ones_so_access_only_ever_narrows()
    {
        var many = Enumerable.Range(0, ChatLimits.MaxAllowedFolders + 25).Select(_ => Guid.NewGuid()).Order().ToList();
        _w.Folders.GetReadableFolderIdsAsync(_w.UserId, Role.Viewer, Arg.Any<CancellationToken>()).Returns(many);
        var chat = _w.AddChat();

        var turn = (await Start(chat.Id)).Value;

        turn.Request.AllowedFolderIds.ShouldBe(many.Take(ChatLimits.MaxAllowedFolders));
        turn.AllowedFoldersTruncated.ShouldBeTrue();
    }

    [Fact]
    public async Task The_first_folders_are_the_same_whatever_order_the_folder_module_lists_them_in()
    {
        var many = Enumerable.Range(0, ChatLimits.MaxAllowedFolders + 25).Select(_ => Guid.NewGuid()).ToList();
        _w.Folders.GetReadableFolderIdsAsync(_w.UserId, Role.Viewer, Arg.Any<CancellationToken>()).Returns(many.AsEnumerable().Reverse().ToList());
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.AllowedFolderIds.ShouldBe(many.Order().Take(ChatLimits.MaxAllowedFolders));
    }

    [Fact]
    public async Task A_user_with_exactly_the_most_folders_is_not_marked_truncated()
    {
        var exact = Enumerable.Range(0, ChatLimits.MaxAllowedFolders).Select(_ => Guid.NewGuid()).ToList();
        _w.Folders.GetReadableFolderIdsAsync(_w.UserId, Role.Viewer, Arg.Any<CancellationToken>()).Returns(exact);
        var chat = _w.AddChat();

        (await Start(chat.Id)).Value.AllowedFoldersTruncated.ShouldBeFalse();
    }

    [Fact]
    public async Task The_history_is_the_last_six_messages_of_this_chat_oldest_first_without_the_new_question()
    {
        var chat = _w.AddChat();
        for (var i = 0; i < 8; i++)
        {
            _w.AddMessage(chat, i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i}", secondsAgo: 100 - i);
        }

        var request = (await Start(chat.Id, "the new question")).Value.Request;

        request.History.Messages.Select(m => m.Content).ShouldBe(["message 2", "message 3", "message 4", "message 5", "message 6", "message 7"]);
        request.History.Messages.Select(m => m.Role).ShouldBe(["user", "assistant", "user", "assistant", "user", "assistant"]);
        request.History.Summary.ShouldBeNull();
    }

    [Fact]
    public async Task Messages_of_other_chats_are_never_mixed_into_the_history()
    {
        var chat = _w.AddChat();
        var other = _w.AddChat();
        _w.AddMessage(chat, ChatRole.User, "mine", secondsAgo: 30);
        _w.AddMessage(other, ChatRole.User, "someone else's secret question", secondsAgo: 20);
        _w.AddMessage(other, ChatRole.Assistant, "and its answer", secondsAgo: 10);

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Messages.Select(m => m.Content).ShouldBe(["mine"]);
    }

    [Fact]
    public async Task Memories_tools_summary_and_context_token_are_empty_until_their_milestones()
    {
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.AllowedTools.ShouldBeEmpty();
        request.Memories.ShouldBeEmpty();
        request.History.Summary.ShouldBeNull();
        request.ContextToken.ShouldBeNull();
    }

    [Fact]
    public async Task The_request_carries_only_the_fields_of_the_contract_and_no_secret_email_or_token()
    {
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        var json = JsonDocument.Parse(JsonSerializer.Serialize(request, Web)).RootElement;
        json.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["chatId", "correlationId", "question", "user", "allowedFolderIds", "allowedTools", "memories", "history", "contextToken"], ignoreOrder: true);
        json.GetProperty("user").EnumerateObject().Select(p => p.Name).ShouldBe(["id", "name", "role", "department", "language"], ignoreOrder: true);
        json.GetRawText().ShouldNotContain("@");
    }

    [Fact]
    public async Task The_first_question_names_a_chat_that_is_still_called_New_chat()
    {
        var chat = _w.AddChat();

        await Start(chat.Id, "What is the notice period for resignation?");

        chat.Title.ShouldBe("What is the notice period for resignation?");
    }

    [Fact]
    public async Task A_later_question_does_not_rename_the_chat()
    {
        var chat = _w.AddChat();
        _w.AddMessage(chat, ChatRole.User, "earlier question", secondsAgo: 60);

        await Start(chat.Id, "a new question");

        chat.Title.ShouldBe(Chat.DefaultTitle);
    }

    [Fact]
    public async Task The_chat_is_touched_so_it_moves_to_the_top_of_the_list()
    {
        var chat = _w.AddChat();
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddHours(2);

        await Start(chat.Id);

        chat.UpdatedAt.ShouldBe(_w.Clock.UtcNow);
    }

    [Fact]
    public async Task Someone_elses_chat_is_not_found_and_nothing_is_saved()
    {
        var chat = _w.AddChat(owner: Guid.NewGuid());

        var result = await Start(chat.Id);

        result.Error.ShouldBe(ChatErrors.NotFound);
        _w.Db.ChatMessages.ShouldBeEmpty();
        _w.Db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Not_even_an_Admin_may_ask_in_someone_elses_chat()
    {
        var admin = new ChatWorld(Role.Admin);
        var chat = admin.AddChat(owner: Guid.NewGuid());

        var result = await admin.Start().Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None);

        result.Error.ShouldBe(ChatErrors.NotFound);
        admin.Db.ChatMessages.ShouldBeEmpty();
        await admin.Folders.DidNotReceiveWithAnyArgs().GetReadableFolderIdsAsync(default, default, default);
    }

    [Fact]
    public async Task An_unknown_chat_is_not_found_exactly_like_someone_elses()
    {
        var result = await Start(Guid.NewGuid());

        result.Error.ShouldBe(ChatErrors.NotFound);
    }

    [Fact]
    public async Task A_valid_token_for_a_user_that_no_longer_exists_is_not_signed_in()
    {
        _w.Users.GetContextAsync(_w.UserId, Arg.Any<CancellationToken>()).Returns((UserContext?)null);
        var chat = _w.AddChat();

        var result = await Start(chat.Id);

        result.Error.Type.ShouldBe(ErrorType.Unauthorized);
        _w.Db.ChatMessages.ShouldBeEmpty();
    }
}
