using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Identity;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// Acceptance criteria C11 (private chats), C12 (the question is saved first) and C13 (what the AI service is sent), extended by
/// N2: the caller's memories, the summary, every un-summarised message (at most 20) and the names of the readable folders only.
/// </summary>
public class StartChatTurnTests
{
    private const int MaxHistoryMessages = 20;
    private const int MaxMemories = 20;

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
        _w.CanRead((_w.FolderA, ChatWorld.FolderAName), (_w.FolderB, ChatWorld.FolderBName));
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.AllowedFolderIds.ShouldBe([_w.FolderA, _w.FolderB], ignoreOrder: true);
    }

    [Fact]
    public async Task A_caller_who_can_read_nothing_sends_an_empty_list_never_everything()
    {
        _w.CanRead();
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.AllowedFolderIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_folders_come_from_the_role_of_the_caller()
    {
        var admin = new ChatWorld(Role.Admin);
        admin.CanReadIds([admin.FolderA, admin.FolderB]);
        var chat = admin.AddChat();

        var request = (await admin.Start().Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None)).Value.Request;

        request.User.Role.ShouldBe("Admin");
        request.AllowedFolderIds.Count.ShouldBe(2);
        request.Folders.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_user_who_can_read_more_than_the_AI_service_accepts_gets_the_first_ones_so_access_only_ever_narrows()
    {
        var many = Enumerable.Range(0, ChatLimits.MaxAllowedFolders + 25).Select(_ => Guid.NewGuid()).Order().ToList();
        _w.CanReadIds(many);
        var chat = _w.AddChat();

        var turn = (await Start(chat.Id)).Value;

        turn.Request.AllowedFolderIds.ShouldBe(many.Take(ChatLimits.MaxAllowedFolders));
        turn.AllowedFoldersTruncated.ShouldBeTrue();
    }

    [Fact]
    public async Task The_first_folders_are_the_same_whatever_order_the_folder_module_lists_them_in()
    {
        var many = Enumerable.Range(0, ChatLimits.MaxAllowedFolders + 25).Select(_ => Guid.NewGuid()).ToList();
        _w.CanReadIds(many.AsEnumerable().Reverse().ToList());
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.AllowedFolderIds.ShouldBe(many.Order().Take(ChatLimits.MaxAllowedFolders));
    }

    [Fact]
    public async Task A_user_with_exactly_the_most_folders_is_not_marked_truncated()
    {
        var exact = Enumerable.Range(0, ChatLimits.MaxAllowedFolders).Select(_ => Guid.NewGuid()).ToList();
        _w.CanReadIds(exact);
        var chat = _w.AddChat();

        (await Start(chat.Id)).Value.AllowedFoldersTruncated.ShouldBeFalse();
    }

    // --- N2: folder names -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_names_of_the_readable_folders_are_sent_with_their_ids()
    {
        _w.CanRead((_w.FolderA, ChatWorld.FolderAName), (_w.FolderB, ChatWorld.FolderBName));
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.Folders.ShouldBe(
            [new AiChatFolder(_w.FolderA, ChatWorld.FolderAName), new AiChatFolder(_w.FolderB, ChatWorld.FolderBName)], ignoreOrder: true);
    }

    [Fact]
    public async Task The_name_of_a_folder_the_caller_cannot_read_is_never_sent()
    {
        // FolderB exists in the world, but the Folders contract does not list it for this caller.
        _w.CanRead((_w.FolderA, ChatWorld.FolderAName));
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.Folders.Select(f => f.Id).ShouldNotContain(_w.FolderB);
        JsonSerializer.Serialize(request, Web).ShouldNotContain(ChatWorld.FolderBName);
    }

    [Fact]
    public async Task A_caller_who_can_read_nothing_sends_no_folder_names_either()
    {
        _w.CanRead();
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.Folders.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_folder_names_cover_exactly_the_folders_of_the_allowed_list_in_the_same_order()
    {
        var many = Enumerable.Range(0, ChatLimits.MaxAllowedFolders + 25).Select(_ => Guid.NewGuid()).ToList();
        _w.CanReadIds(many);
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.Folders.Count.ShouldBe(ChatLimits.MaxAllowedFolders);
        request.Folders.Select(f => f.Id).ShouldBe(request.AllowedFolderIds);
    }

    // --- N2: history ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_history_is_every_message_of_this_chat_oldest_first_without_the_new_question()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);

        var request = (await Start(chat.Id, "the new question")).Value.Request;

        request.History.Messages.Select(m => m.Content).ShouldBe(Enumerable.Range(0, 8).Select(i => $"message {i}"));
        request.History.Messages.Select(m => m.Role).ShouldBe(["user", "assistant", "user", "assistant", "user", "assistant", "user", "assistant"]);
        request.History.Summary.ShouldBeNull();
    }

    [Fact]
    public async Task At_most_the_newest_20_messages_are_sent_oldest_first()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 25);

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Messages.Count.ShouldBe(MaxHistoryMessages);
        request.History.Messages.Select(m => m.Content).ShouldBe(Enumerable.Range(5, 20).Select(i => $"message {i}"));
    }

    [Fact]
    public async Task Exactly_20_messages_are_all_sent()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, MaxHistoryMessages);

        (await Start(chat.Id)).Value.Request.History.Messages.Count.ShouldBe(MaxHistoryMessages);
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
    public async Task Messages_with_the_same_timestamp_keep_a_stable_order_by_id()
    {
        var chat = _w.AddChat();
        var at = _w.Clock.UtcNow.AddMinutes(-5);
        var same = Enumerable.Range(0, 5).Select(i => ChatMessage.FromUser(chat.Id, $"tie {i}", at)).ToList();
        _w.Db.ChatMessages.AddRange(same);

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Messages.Select(m => m.Content).ShouldBe(same.OrderBy(m => m.Id).Select(m => m.Content));
    }

    // --- N2/N4: the summary -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_summary_and_only_the_messages_after_it_are_sent()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 10);
        chat.ApplySummary("The user asked about leave rules.", 4, _w.Clock.UtcNow);

        var request = (await Start(chat.Id, "the new question")).Value.Request;

        request.History.Summary.ShouldBe("The user asked about leave rules.");
        request.History.Messages.Select(m => m.Content).ShouldBe(Enumerable.Range(4, 6).Select(i => $"message {i}"));
    }

    [Fact]
    public async Task The_summary_is_skipped_in_the_same_order_the_messages_are_listed_in()
    {
        // The oldest N messages by (CreatedAt, Id) are the covered ones, ties included.
        var chat = _w.AddChat();
        var at = _w.Clock.UtcNow.AddMinutes(-5);
        var same = Enumerable.Range(0, 6).Select(i => ChatMessage.FromUser(chat.Id, $"tie {i}", at)).ToList();
        _w.Db.ChatMessages.AddRange(same);
        chat.ApplySummary("covers the first two", 2, _w.Clock.UtcNow);

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Messages.Select(m => m.Content).ShouldBe(same.OrderBy(m => m.Id).Skip(2).Select(m => m.Content));
    }

    [Fact]
    public async Task The_newest_20_are_taken_from_the_messages_after_the_summary()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 30);
        chat.ApplySummary("summary", 4, _w.Clock.UtcNow);

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Messages.Select(m => m.Content).ShouldBe(Enumerable.Range(10, 20).Select(i => $"message {i}"));
    }

    [Fact]
    public async Task When_the_summary_covers_every_message_only_the_summary_is_sent()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 6);
        chat.ApplySummary("everything so far", 6, _w.Clock.UtcNow);

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Summary.ShouldBe("everything so far");
        request.History.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_count_larger_than_the_messages_of_the_chat_sends_no_messages_and_does_not_fail()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 3);
        chat.ApplySummary("summary", 99, _w.Clock.UtcNow);

        var result = await Start(chat.Id);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Request.History.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_chats_summary_is_never_sent()
    {
        var chat = _w.AddChat();
        var other = _w.AddChat();
        _w.AddConversation(other, 6);
        other.ApplySummary("the secret summary of another chat", 4, _w.Clock.UtcNow);

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Summary.ShouldBeNull();
        JsonSerializer.Serialize(request, Web).ShouldNotContain("secret summary");
    }

    [Fact]
    public async Task Starting_a_turn_does_not_change_the_summary_or_the_count()
    {
        var chat = _w.AddChat();
        _w.AddConversation(chat, 8);
        chat.ApplySummary("kept", 4, _w.Clock.UtcNow);

        await Start(chat.Id);

        chat.HistorySummary.ShouldBe("kept");
        chat.SummarizedMessageCount.ShouldBe(4);
    }

    // --- N2: memories ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_callers_memories_are_sent_oldest_first_with_their_ids()
    {
        var newer = _w.AddMemory("Always answer in Hindi", minutesAgo: 5);
        var older = _w.AddMemory("Prefers short answers", minutesAgo: 60);
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.Memories.ShouldBe([new AiChatMemory(older.Id, "Prefers short answers"), new AiChatMemory(newer.Id, "Always answer in Hindi")]);
    }

    [Fact]
    public async Task Memories_of_other_users_are_never_sent()
    {
        var mine = _w.AddMemory("Prefers short answers");
        _w.AddMemory("Works in the Pune office", owner: Guid.NewGuid());
        _w.AddMemory("Likes tables", owner: Guid.NewGuid());
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.Memories.Select(m => m.Id).ShouldBe([mine.Id]);
        JsonSerializer.Serialize(request, Web).ShouldNotContain("Pune");
    }

    [Fact]
    public async Task A_user_without_memories_sends_an_empty_list()
    {
        _w.AddMemory("Not mine", owner: Guid.NewGuid());
        var chat = _w.AddChat();

        (await Start(chat.Id)).Value.Request.Memories.ShouldBeEmpty();
    }

    [Fact]
    public async Task At_most_20_memories_are_sent_oldest_first()
    {
        for (var i = 0; i < MaxMemories + 2; i++)
        {
            _w.AddMemory($"memory {i:00}", minutesAgo: 1000 - i);
        }

        var chat = _w.AddChat();

        var texts = (await Start(chat.Id)).Value.Request.Memories.Select(m => m.Text).ToList();

        texts.Count.ShouldBe(MaxMemories);
        texts.ShouldBe(texts.OrderBy(text => text, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_memory_is_not_sent_as_a_history_message()
    {
        _w.AddMemory("Prefers short answers");
        var chat = _w.AddChat();

        var request = (await Start(chat.Id)).Value.Request;

        request.History.Messages.ShouldBeEmpty();
    }

    // --- the contract ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Tools_and_the_context_token_are_empty_until_M6_and_a_new_chat_has_no_memories_or_summary()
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
        _w.AddMemory("Prefers short answers");
        var chat = _w.AddChat();
        _w.AddConversation(chat, 4);
        chat.ApplySummary("The user asked about leave.", 2, _w.Clock.UtcNow);

        var request = (await Start(chat.Id)).Value.Request;

        var json = JsonDocument.Parse(JsonSerializer.Serialize(request, Web)).RootElement;
        json.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["chatId", "correlationId", "question", "user", "allowedFolderIds", "folders", "allowedTools", "memories", "history", "contextToken"],
            ignoreOrder: true);
        json.GetProperty("user").EnumerateObject().Select(p => p.Name).ShouldBe(["id", "name", "role", "department", "language"], ignoreOrder: true);
        json.GetProperty("folders")[0].EnumerateObject().Select(p => p.Name).ShouldBe(["id", "name"], ignoreOrder: true);
        json.GetProperty("memories")[0].EnumerateObject().Select(p => p.Name).ShouldBe(["id", "text"], ignoreOrder: true);
        json.GetProperty("history").EnumerateObject().Select(p => p.Name).ShouldBe(["summary", "messages"], ignoreOrder: true);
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
        await admin.Folders.DidNotReceiveWithAnyArgs().GetReadableFoldersAsync(default, default, default);
    }

    [Fact]
    public async Task Nobody_gets_the_memories_or_summary_of_someone_elses_chat_not_even_an_Admin()
    {
        var admin = new ChatWorld(Role.Admin);
        var chat = admin.AddChat(owner: Guid.NewGuid());
        chat.ApplySummary("private summary", 2, admin.Clock.UtcNow);
        admin.AddMemory("Mine", owner: admin.UserId);

        var result = await admin.Start().Handle(new StartChatTurnCommand(chat.Id, "Q"), CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        admin.Ai.Requests.ShouldBeEmpty();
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
