using DocuMind.Application.Abstractions;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>Acceptance criterion C11: chats are private. Create, list, read and delete work on the caller's own chats and nobody else's.</summary>
public class ChatManagementTests
{
    private readonly ChatWorld _w = new();

    // --- create ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_new_chat_belongs_to_the_caller_and_is_called_New_chat_until_the_first_question()
    {
        var result = await _w.Create().Handle(new CreateChatCommand(null), CancellationToken.None);

        var chat = _w.Db.Chats.ShouldHaveSingleItem();
        chat.UserId.ShouldBe(_w.UserId);
        result.Value.Id.ShouldBe(chat.Id);
        result.Value.Title.ShouldBe(Chat.DefaultTitle);
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_chat_can_be_created_with_a_title()
    {
        var result = await _w.Create().Handle(new CreateChatCommand("Leave policy"), CancellationToken.None);

        result.Value.Title.ShouldBe("Leave policy");
    }

    [Fact]
    public async Task At_the_limit_a_new_chat_is_a_conflict_nothing_is_created_and_nothing_is_deleted()
    {
        _w.MaxChatsPerUser = 3;
        var existing = new[] { _w.AddChat(), _w.AddChat(), _w.AddChat() };

        var result = await _w.Create().Handle(new CreateChatCommand("one too many"), CancellationToken.None);

        result.Error.ShouldBe(ChatErrors.LimitReached);
        result.Error.Type.ShouldBe(ErrorType.Conflict);
        result.Error.Code.ShouldBe("Chat.LimitReached");
        _w.Db.Chats.ShouldBe(existing, ignoreOrder: true); // no chat was added, and none was removed to make room
        _w.Db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Just_below_the_limit_a_chat_can_still_be_created()
    {
        _w.MaxChatsPerUser = 3;
        _w.AddChat();
        _w.AddChat();

        var result = await _w.Create().Handle(new CreateChatCommand(null), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        _w.Db.Chats.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Only_my_own_chats_count_towards_my_limit()
    {
        _w.MaxChatsPerUser = 2;
        _w.AddChat(owner: Guid.NewGuid());
        _w.AddChat(owner: Guid.NewGuid());
        _w.AddChat(owner: Guid.NewGuid());
        _w.AddChat();

        var result = await _w.Create().Handle(new CreateChatCommand(null), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Deleting_a_chat_makes_room_for_a_new_one()
    {
        _w.MaxChatsPerUser = 1;
        var chat = _w.AddChat();
        (await _w.Create().Handle(new CreateChatCommand(null), CancellationToken.None)).Error.ShouldBe(ChatErrors.LimitReached);

        await Delete(_w, chat.Id);
        var again = await _w.Create().Handle(new CreateChatCommand(null), CancellationToken.None);

        again.IsSuccess.ShouldBeTrue();
    }

    // --- list ------------------------------------------------------------------------------------------------------------

    private static Task<Result<PagedResult<ChatSummary>>> List(ChatWorld world, int page = 1, int pageSize = 50) =>
        new ListMyChatsQueryHandler(world.CurrentUser, world.Db.Context).Handle(new ListMyChatsQuery(page, pageSize), CancellationToken.None);

    [Fact]
    public async Task The_list_has_only_my_chats_most_recently_active_first()
    {
        var older = _w.AddChat(title: "older");
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(10);
        var newer = _w.AddChat(title: "newer");
        _w.AddChat(owner: Guid.NewGuid(), title: "another user chat");

        var result = await List(_w);

        result.Value.Items.Select(c => c.Id).ShouldBe([newer.Id, older.Id]);
        result.Value.TotalCount.ShouldBe(2);
    }

    [Fact]
    public async Task Not_even_an_Admin_sees_other_users_chats_in_the_list()
    {
        var admin = new ChatWorld(Role.Admin);
        admin.AddChat(owner: Guid.NewGuid(), title: "a viewer chat");

        var result = await List(admin);

        result.Value.Items.ShouldBeEmpty();
        result.Value.TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task The_list_is_paged()
    {
        for (var i = 0; i < 5; i++)
        {
            _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(1);
            _w.AddChat(title: $"chat {i}");
        }

        var second = await List(_w, page: 2, pageSize: 2);

        second.Value.Items.Select(c => c.Title).ShouldBe(["chat 2", "chat 1"]);
        second.Value.TotalCount.ShouldBe(5);
        second.Value.Page.ShouldBe(2);
    }

    // --- messages --------------------------------------------------------------------------------------------------------

    private static Task<Result<PagedResult<ChatMessageItem>>> Messages(ChatWorld world, Guid chatId, int page = 1, int pageSize = 200) =>
        new GetChatMessagesQueryHandler(world.CurrentUser, world.Db.Context).Handle(new GetChatMessagesQuery(chatId, page, pageSize), CancellationToken.None);

    [Fact]
    public async Task The_owner_reads_the_messages_of_a_chat_oldest_first_with_the_assistant_details()
    {
        var chat = _w.AddChat();
        _w.AddMessage(chat, ChatRole.Assistant, "the answer", secondsAgo: 5);
        _w.AddMessage(chat, ChatRole.User, "the question", secondsAgo: 10);

        var result = await Messages(_w, chat.Id);

        result.Value.Items.Select(m => m.Content).ShouldBe(["the question", "the answer"]);
        result.Value.Items[0].Role.ShouldBe(ChatRole.User);
        var answer = result.Value.Items[1];
        answer.Role.ShouldBe(ChatRole.Assistant);
        answer.Model.ShouldBe("fake-model");
        answer.Intent.ShouldBe("document_question");
        answer.TemplateVersion.ShouldBe("system.v1");
        answer.TokensIn.ShouldBe(10);
    }

    [Fact]
    public async Task Citations_of_a_message_come_back_as_a_list()
    {
        var chat = _w.AddChat();
        var documentId = Guid.NewGuid();
        var citations = $$"""[{"n":1,"documentId":"{{documentId}}","fileName":"Leave policy.pdf","page":3}]""";
        _w.Db.ChatMessages.Add(ChatMessage.FromAssistant(chat.Id, "a", citations, null, null, null, null, null, false, _w.Clock.UtcNow));

        var result = await Messages(_w, chat.Id);

        result.Value.Items.Single().Citations.ShouldBe([new AiCitation(1, documentId, "Leave policy.pdf", 3)]);
    }

    [Fact]
    public async Task A_citations_column_that_cannot_be_read_does_not_hide_the_message()
    {
        var chat = _w.AddChat();
        _w.Db.ChatMessages.Add(ChatMessage.FromAssistant(chat.Id, "still shown", "{not json", null, null, null, null, null, false, _w.Clock.UtcNow));

        var result = await Messages(_w, chat.Id);

        result.Value.Items.Single().Content.ShouldBe("still shown");
        result.Value.Items.Single().Citations.ShouldBeNull();
    }

    [Fact]
    public async Task Another_users_chat_has_no_messages_to_read_for_anybody_Admin_included()
    {
        var admin = new ChatWorld(Role.Admin);
        var chat = admin.AddChat(owner: Guid.NewGuid());
        admin.AddMessage(chat, ChatRole.User, "private", secondsAgo: 10);

        var result = await Messages(admin, chat.Id);

        result.Error.ShouldBe(ChatErrors.NotFound);
    }

    [Fact]
    public async Task An_unknown_chat_is_not_found()
    {
        (await Messages(_w, Guid.NewGuid())).Error.ShouldBe(ChatErrors.NotFound);
    }

    [Fact]
    public async Task Messages_are_paged()
    {
        var chat = _w.AddChat();
        for (var i = 0; i < 5; i++)
        {
            _w.AddMessage(chat, ChatRole.User, $"m{i}", secondsAgo: 100 - i);
        }

        var result = await Messages(_w, chat.Id, page: 2, pageSize: 2);

        result.Value.Items.Select(m => m.Content).ShouldBe(["m2", "m3"]);
        result.Value.TotalCount.ShouldBe(5);
    }

    // --- delete ----------------------------------------------------------------------------------------------------------

    private static Task<Result> Delete(ChatWorld world, Guid chatId) =>
        new DeleteChatCommandHandler(world.CurrentUser, world.Db.Context, world.Audit).Handle(new DeleteChatCommand(chatId), CancellationToken.None);

    [Fact]
    public async Task The_owner_can_delete_a_chat_and_the_deletion_is_audited()
    {
        var chat = _w.AddChat();

        var result = await Delete(_w, chat.Id);

        result.IsSuccess.ShouldBeTrue();
        _w.Db.Chats.ShouldBeEmpty();
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ChatDeleted);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(_w.UserId);
        entry.ResourceId.ShouldBe(chat.Id.ToString());
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Nobody_deletes_somebody_elses_chat_not_even_an_Admin()
    {
        var admin = new ChatWorld(Role.Admin);
        var chat = admin.AddChat(owner: Guid.NewGuid());

        var result = await Delete(admin, chat.Id);

        result.Error.ShouldBe(ChatErrors.NotFound);
        admin.Db.Chats.ShouldContain(chat);
        admin.Audit.Entries.ShouldBeEmpty();
        admin.Db.SaveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Deleting_an_unknown_chat_is_not_found()
    {
        (await Delete(_w, Guid.NewGuid())).Error.ShouldBe(ChatErrors.NotFound);
    }

    // --- anonymous -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_a_signed_in_user_every_handler_says_not_signed_in()
    {
        var anonymous = new ChatWorld();
        anonymous.CurrentUser.UserId = null;

        (await List(anonymous)).Error.ShouldBe(CommonErrors.NotSignedIn);
        (await Messages(anonymous, Guid.NewGuid())).Error.ShouldBe(CommonErrors.NotSignedIn);
        (await Delete(anonymous, Guid.NewGuid())).Error.ShouldBe(CommonErrors.NotSignedIn);
        (await anonymous.Create().Handle(new CreateChatCommand(null), CancellationToken.None)).Error.ShouldBe(CommonErrors.NotSignedIn);
    }
}
