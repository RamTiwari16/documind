using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Contracts.Audit;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>Acceptance criteria C12 (assistant message and audit row saved atomically) and C16 (audit rows for every kind of turn, with no text).</summary>
public class CompleteChatTurnTests
{
    private const string Question = "What is the notice period for the confidential merger?";
    private const string Answer = "The notice period is three months [1], according to the confidential memo.";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly ChatWorld _w = new();
    private readonly Guid _documentId = Guid.NewGuid();

    private CompleteChatTurnCommand Command(
        Chat chat,
        ChatTurnOutcome outcome = ChatTurnOutcome.Answered,
        string? answer = Answer,
        string? error = null,
        params string[] flags) =>
        new(
            chat.Id,
            outcome,
            _w.Clock.UtcNow.AddMilliseconds(-840),
            answer,
            [ChatWorld.Cite(_documentId, 1, "Leave policy.pdf", 3)],
            "document_question",
            "fake-model",
            "system.v1",
            120,
            12,
            FallbackUsed: false,
            flags,
            error);

    [Fact]
    public async Task The_assistant_message_and_the_audit_row_are_saved_by_one_save()
    {
        var chat = _w.AddChat();

        var result = await _w.Complete().Handle(Command(chat), CancellationToken.None);

        _w.Db.SaveCalls.ShouldBe(1); // one save: both exist or neither does
        var message = _w.Db.ChatMessages.ShouldHaveSingleItem();
        _w.Audit.Entries.ShouldHaveSingleItem();
        result.Value.MessageId.ShouldBe(message.Id);
    }

    [Fact]
    public async Task The_assistant_message_records_content_citations_intent_model_template_tokens_and_fallback_flag()
    {
        var chat = _w.AddChat();

        await _w.Complete().Handle(Command(chat) with { FallbackUsed = true }, CancellationToken.None);

        var message = _w.Db.ChatMessages.Single();
        message.Role.ShouldBe(ChatRole.Assistant);
        message.Content.ShouldBe(Answer);
        message.Intent.ShouldBe("document_question");
        message.Model.ShouldBe("fake-model");
        message.TemplateVersion.ShouldBe("system.v1");
        message.TokensIn.ShouldBe(120);
        message.TokensOut.ShouldBe(12);
        message.FallbackUsed.ShouldBeTrue();
        var citations = JsonSerializer.Deserialize<List<AiCitation>>(message.CitationsJson!, Web)!;
        citations.ShouldBe([new AiCitation(1, _documentId, "Leave policy.pdf", 3)]);
    }

    [Fact]
    public async Task An_answer_without_citations_stores_no_citations_json()
    {
        var chat = _w.AddChat();

        await _w.Complete().Handle(Command(chat) with { Citations = [] }, CancellationToken.None);

        _w.Db.ChatMessages.Single().CitationsJson.ShouldBeNull();
    }

    [Fact]
    public async Task The_audit_row_has_ids_counts_flags_and_timings_but_never_the_question_or_the_answer()
    {
        var chat = _w.AddChat();

        await _w.Complete().Handle(Command(chat, flags: ["input_injection_suspected"]), CancellationToken.None);

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(_w.UserId);
        entry.ResourceType.ShouldBe("Chat");
        entry.ResourceId.ShouldBe(chat.Id.ToString());
        entry.Details.ShouldBe($"chat={chat.Id};sources=1");
        entry.Ai.ShouldNotBeNull();
        entry.Ai.Intent.ShouldBe("document_question");
        entry.Ai.Model.ShouldBe("fake-model");
        entry.Ai.TemplateVersion.ShouldBe("system.v1");
        entry.Ai.TokensIn.ShouldBe(120);
        entry.Ai.TokensOut.ShouldBe(12);
        entry.Ai.LatencyMs.ShouldBe(840);
        entry.Ai.GuardrailFlags.ShouldBe("input_injection_suspected");
        JsonSerializer.Deserialize<List<Guid>>(entry.Ai.SourcesJson!).ShouldBe([_documentId]);

        var everything = JsonSerializer.Serialize(entry);
        everything.ShouldNotContain("notice period");
        everything.ShouldNotContain("merger");
        everything.ShouldNotContain("memo");
        everything.ShouldNotContain("Leave policy"); // not even a file name
    }

    [Fact]
    public async Task The_same_document_cited_twice_is_one_source()
    {
        var chat = _w.AddChat();
        var twice = Command(chat) with { Citations = [ChatWorld.Cite(_documentId, 1, "a.pdf", 1), ChatWorld.Cite(_documentId, 2, "a.pdf", 7)] };

        await _w.Complete().Handle(twice, CancellationToken.None);

        _w.Audit.Entries.Single().Details.ShouldBe($"chat={chat.Id};sources=1");
    }

    [Theory]
    [InlineData(ChatTurnOutcome.Answered, "chat.message_answered", AuditOutcome.Success)]
    [InlineData(ChatTurnOutcome.NoRelevantChunks, "chat.no_relevant_chunks", AuditOutcome.Success)]
    [InlineData(ChatTurnOutcome.Refused, "chat.message_refused", AuditOutcome.Denied)]
    [InlineData(ChatTurnOutcome.AnswerBlocked, "chat.answer_blocked", AuditOutcome.Denied)]
    [InlineData(ChatTurnOutcome.PermissionLeakBlocked, "chat.permission_leak_blocked", AuditOutcome.Denied)]
    [InlineData(ChatTurnOutcome.Failed, "chat.message_failed", AuditOutcome.Failure)]
    [InlineData(ChatTurnOutcome.Aborted, "chat.message_aborted", AuditOutcome.Failure)]
    public async Task Each_kind_of_turn_leaves_its_own_audit_action_and_outcome(ChatTurnOutcome outcome, string action, AuditOutcome auditOutcome)
    {
        var chat = _w.AddChat();

        await _w.Complete().Handle(Command(chat, outcome), CancellationToken.None);

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(action);
        entry.Outcome.ShouldBe(auditOutcome);
    }

    [Fact]
    public async Task A_failure_records_its_error_code_in_the_details()
    {
        var chat = _w.AddChat();

        await _w.Complete().Handle(Command(chat, ChatTurnOutcome.Failed, error: "llm_timeout"), CancellationToken.None);

        _w.Audit.Entries.Single().Details.ShouldEndWith(";error=llm_timeout");
    }

    [Fact]
    public async Task A_turn_without_an_answer_text_stores_no_assistant_message_but_is_still_audited()
    {
        var chat = _w.AddChat();

        var result = await _w.Complete().Handle(Command(chat, ChatTurnOutcome.Aborted, answer: null), CancellationToken.None);

        _w.Db.ChatMessages.ShouldBeEmpty();
        result.Value.MessageId.ShouldBeNull();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageAborted);
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task The_chat_is_touched_when_an_assistant_message_is_added()
    {
        var chat = _w.AddChat();
        _w.Clock.UtcNow = _w.Clock.UtcNow.AddMinutes(3);

        await _w.Complete().Handle(Command(chat), CancellationToken.None);

        chat.UpdatedAt.ShouldBe(_w.Clock.UtcNow);
    }

    [Fact]
    public async Task A_chat_that_was_deleted_meanwhile_gets_no_message_but_the_turn_is_still_audited()
    {
        var gone = Chat.Create(_w.UserId, null, _w.Clock.UtcNow); // never added to the database

        var result = await _w.Complete().Handle(Command(gone), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value.MessageId.ShouldBeNull();
        _w.Db.ChatMessages.ShouldBeEmpty();
        _w.Audit.Entries.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_message_is_never_attached_to_someone_elses_chat()
    {
        var others = _w.AddChat(owner: Guid.NewGuid());

        var result = await _w.Complete().Handle(Command(others), CancellationToken.None);

        _w.Db.ChatMessages.ShouldBeEmpty();
        result.Value.MessageId.ShouldBeNull();
        others.UpdatedAt.ShouldBe(others.CreatedAt);
    }

    [Fact]
    public async Task The_audit_actor_is_the_signed_in_user_not_whatever_the_command_claims()
    {
        var chat = _w.AddChat();

        await _w.Complete().Handle(Command(chat), CancellationToken.None);

        _w.Audit.Entries.Single().UserId.ShouldBe(_w.CurrentUser.UserId);
    }

    [Fact]
    public async Task A_failed_save_leaves_neither_the_message_nor_the_audit_row()
    {
        // One SaveChanges for both: when it fails, nothing of either was committed.
        var chat = _w.AddChat();
        _w.Db.SaveException = new InvalidOperationException("database down");

        await Should.ThrowAsync<InvalidOperationException>(() => _w.Complete().Handle(Command(chat), CancellationToken.None));

        _w.Db.SaveCalls.ShouldBe(1);
    }
}
