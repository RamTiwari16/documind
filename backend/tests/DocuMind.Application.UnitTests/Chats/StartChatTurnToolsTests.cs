using DocuMind.Application.Chats;
using DocuMind.Domain.Contracts.Identity;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// What a turn sends about tools (M6 plan N6): <c>allowedTools</c> from the caller's CURRENT role, and a context token issued per turn for
/// this user and this chat (the token never carries a role: .NET reads that from the database on every call).
/// </summary>
public class StartChatTurnToolsTests
{
    private static readonly string[] FourTools = ["list_my_folders", "search_files", "get_document_info", "summarize_document"];

    private static async Task<(ChatWorld World, ChatTurn Turn, DocuMind.Domain.Chats.Chat Chat)> StartAsRole(Role role)
    {
        var w = new ChatWorld(role);
        var chat = w.AddChat();
        var turn = (await w.Start().Handle(new StartChatTurnCommand(chat.Id, "Find the leave policy file"), CancellationToken.None)).Value;
        return (w, turn, chat);
    }

    [Theory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Manager)]
    public async Task A_viewer_and_a_manager_are_offered_the_four_tools_without_get_audit_stats(Role role)
    {
        var (_, turn, _) = await StartAsRole(role);

        turn.Request.AllowedTools.ShouldBe(FourTools, ignoreOrder: true);
        turn.Request.AllowedTools.ShouldNotContain("get_audit_stats");
    }

    [Fact]
    public async Task An_admin_is_offered_all_five_tools()
    {
        var (_, turn, _) = await StartAsRole(Role.Admin);

        turn.Request.AllowedTools.ShouldBe([.. FourTools, "get_audit_stats"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Manager)]
    [InlineData(Role.Admin)]
    public async Task A_turn_with_tools_gets_a_context_token_for_this_user_and_this_chat(Role role)
    {
        var (w, turn, chat) = await StartAsRole(role);

        turn.Request.ContextToken.ShouldNotBeNullOrWhiteSpace();
        w.ContextTokens.Received(1).Issue(w.UserId, chat.Id);
        turn.Request.ContextToken.ShouldBe(w.ContextTokens.Issue(w.UserId, chat.Id).Value);
    }

    [Fact]
    public async Task Every_turn_gets_its_own_token_it_is_not_reused_across_turns()
    {
        var w = new ChatWorld(Role.Viewer);
        var chat = w.AddChat();
        var tokens = new Queue<string>(["token-one", "token-two"]);
        w.ContextTokens.Issue(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(_ => new DocuMind.Application.Contracts.Tools.ContextToken(tokens.Dequeue(), w.Clock.UtcNow.AddSeconds(120)));

        var first = (await w.Start().Handle(new StartChatTurnCommand(chat.Id, "first"), CancellationToken.None)).Value;
        var second = (await w.Start().Handle(new StartChatTurnCommand(chat.Id, "second"), CancellationToken.None)).Value;

        first.Request.ContextToken.ShouldBe("token-one");
        second.Request.ContextToken.ShouldBe("token-two");
    }

    [Fact]
    public async Task No_token_is_issued_for_a_chat_that_is_not_the_callers_the_turn_stops_first()
    {
        var w = new ChatWorld(Role.Viewer);
        var someoneElses = w.AddChat(owner: Guid.NewGuid());

        var result = await w.Start().Handle(new StartChatTurnCommand(someoneElses.Id, "Q"), CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        w.ContextTokens.DidNotReceiveWithAnyArgs().Issue(default, default);
    }

    [Fact]
    public async Task The_token_is_in_the_request_field_for_it_and_nowhere_else_in_what_the_ai_service_is_sent()
    {
        var (_, turn, _) = await StartAsRole(Role.Viewer);
        var token = turn.Request.ContextToken!;

        var request = turn.Request;
        string[] everythingElse =
        [
            request.Question, request.CorrelationId, request.User.Name, request.User.Role, request.User.Department,
            .. request.Folders.Select(f => f.Name), .. request.Memories.Select(m => m.Text), .. request.History.Messages.Select(m => m.Content),
            .. request.AllowedTools,
        ];
        everythingElse.ShouldAllBe(text => !text.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Printing_the_request_does_not_print_the_token_or_the_question()
    {
        var (_, turn, _) = await StartAsRole(Role.Viewer);

        var text = turn.Request.ToString();

        text.ShouldNotContain(turn.Request.ContextToken!);
        text.ShouldNotContain(turn.Request.Question);
    }
}
