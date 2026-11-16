using DocuMind.Application.Chats;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;

namespace DocuMind.Application.UnitTests.Chats;

/// <summary>
/// The processor between the AI service and the client (ADR-010, ADR-011): what is forwarded, what is stored, what is audited,
/// for normal streams and for every abnormal one. Acceptance criteria C12, C14, C15 and C16.
/// </summary>
public class ChatStreamProcessorTests
{
    private readonly ChatWorld _w = new();
    private readonly Guid _readableDocument = Guid.NewGuid();

    private static AiTokenEvent Token(string text) => new(text);

    private async Task<(Result<IAsyncEnumerable<AiChatEvent>> Started, List<AiChatEvent> Events)> RunAsync(
        ChatTurn turn, CancellationToken cancellationToken = default)
    {
        var started = await _w.Processor().StartAsync(turn, cancellationToken);
        var events = new List<AiChatEvent>();
        if (started.IsSuccess)
        {
            await foreach (var chatEvent in started.Value.WithCancellation(cancellationToken))
            {
                events.Add(chatEvent);
            }
        }

        return (started, events);
    }

    private static string Names(IEnumerable<AiChatEvent> events) => string.Join(",", events.Select(e => e switch
    {
        AiMetaEvent => "meta",
        AiTokenEvent => "token",
        AiCitationsEvent => "citations",
        AiDoneEvent => "done",
        AiErrorEvent => "error",
        _ => "?",
    }));

    // --- the normal turn -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_normal_turn_forwards_every_event_in_order_and_adds_the_message_id_to_done()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Three months "), Token("[1]."), new AiCitationsEvent([ChatWorld.Cite(_readableDocument)]), ScriptedAiClient.Done());

        var (started, events) = await RunAsync(turn);

        started.IsSuccess.ShouldBeTrue();
        Names(events).ShouldBe("meta,token,token,citations,done");
        var message = _w.Db.ChatMessages.ShouldHaveSingleItem();
        ((AiDoneEvent)events[^1]).MessageId.ShouldBe(message.Id);
        ((AiDoneEvent)events[^1]).TokensIn.ShouldBe(100);
        ((AiCitationsEvent)events[3]).Citations.Single().DocumentId.ShouldBe(_readableDocument);
    }

    [Fact]
    public async Task The_assistant_message_stores_the_streamed_text_with_the_model_template_citations_and_tokens()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Three months "), Token("[1]."), new AiCitationsEvent([ChatWorld.Cite(_readableDocument)]), ScriptedAiClient.Done());

        await RunAsync(turn);

        var message = _w.Db.ChatMessages.Single();
        message.Content.ShouldBe("Three months [1].");
        message.Model.ShouldBe("fake-model");
        message.TemplateVersion.ShouldBe("system.v1");
        message.Intent.ShouldBe("document_question");
        message.TokensIn.ShouldBe(100);
        message.TokensOut.ShouldBe(10);
        message.CitationsJson.ShouldNotBeNull();
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageAnswered);
        entry.Ai!.Model.ShouldBe("fake-model");
        _w.Db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task The_upstream_call_gets_the_request_the_turn_was_built_with()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("x"), ScriptedAiClient.Done());

        await RunAsync(turn);

        _w.Ai.Requests.ShouldHaveSingleItem().ShouldBeSameAs(turn.Request);
    }

    [Fact]
    public async Task No_relevant_chunks_is_a_normal_answer_audited_as_such()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("I could not find this."), ScriptedAiClient.Done(GuardrailFlagNames.NoRelevantChunks));

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        _w.Db.ChatMessages.Single().Content.ShouldBe("I could not find this.");
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatNoRelevantChunks);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.Ai!.GuardrailFlags.ShouldBe("no_relevant_chunks");
    }

    [Fact]
    public async Task A_polite_refusal_is_audited_as_refused()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("I cannot help with that."), ScriptedAiClient.Done(GuardrailFlagNames.Refused));

        await RunAsync(turn);

        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageRefused);
        _w.Db.ChatMessages.Single().Content.ShouldBe("I cannot help with that.");
    }

    [Fact]
    public async Task Flags_that_are_not_plain_names_are_dropped_before_they_are_recorded_or_forwarded()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("x"), ScriptedAiClient.Done("input_injection_suspected", "<script>alert(1)</script>", "bad flag;drop"));

        var (_, events) = await RunAsync(turn);

        ((AiDoneEvent)events[^1]).GuardrailFlags.ShouldBe(["input_injection_suspected"]);
        _w.Audit.Entries.Single().Ai!.GuardrailFlags.ShouldBe("input_injection_suspected");
    }

    [Fact]
    public async Task An_event_this_version_does_not_know_is_ignored_not_forwarded()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), new UnknownEvent(), Token("x"), ScriptedAiClient.Done());

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
    }

    private sealed record UnknownEvent : AiChatEvent;

    // --- C14: a citation the caller may not read ------------------------------------------------------------------------

    [Fact]
    public async Task A_cited_document_in_a_folder_the_caller_cannot_read_ends_the_stream_with_an_error_and_is_never_forwarded()
    {
        var hidden = Guid.NewGuid();
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [_readableDocument] = _w.FolderA, [hidden] = _w.FolderB });
        var turn = _w.Turn(allowedFolders: [_w.FolderA]);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Secret salary figures "),
            new AiCitationsEvent([ChatWorld.Cite(_readableDocument), ChatWorld.Cite(hidden, 2, "Salaries.pdf", 1)]), ScriptedAiClient.Done());

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,error"); // no citations, no done
        ((AiErrorEvent)events[^1]).Code.ShouldBe(AiChatErrorCodes.AnswerBlocked);
        events.OfType<AiCitationsEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_blocked_citation_stores_the_fixed_fallback_not_the_streamed_text_and_audits_the_block()
    {
        var hidden = Guid.NewGuid();
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [hidden] = _w.FolderB });
        var turn = _w.Turn(allowedFolders: [_w.FolderA]);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Secret salary figures"), new AiCitationsEvent([ChatWorld.Cite(hidden)]), ScriptedAiClient.Done());

        await RunAsync(turn);

        var message = _w.Db.ChatMessages.Single();
        message.Content.ShouldBe(ChatFallbackText.NotAnswered("en"));
        message.Content.ShouldNotContain("salary");
        message.CitationsJson.ShouldBeNull();
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatPermissionLeakBlocked);
        entry.Outcome.ShouldBe(AuditOutcome.Denied);
        entry.Ai!.GuardrailFlags.ShouldBe("permission_leak_blocked");
        entry.Ai.SourcesJson.ShouldBeNull(); // the blocked document is not recorded as a source of anything
    }

    [Fact]
    public async Task A_cited_document_that_does_not_exist_blocks_the_answer_but_is_audited_as_a_failure_not_a_leak()
    {
        var ghost = Guid.NewGuid();
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, Guid>());
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("x"), new AiCitationsEvent([ChatWorld.Cite(ghost)]), ScriptedAiClient.Done());

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,error");
        events.OfType<AiCitationsEvent>().ShouldBeEmpty();
        _w.Db.ChatMessages.Single().Content.ShouldBe(ChatFallbackText.NotAnswered("en"));
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        entry.Ai!.GuardrailFlags.ShouldBe("citation_document_missing");
        entry.Details!.ShouldContain($";blocked={ghost}");
    }

    [Fact]
    public async Task A_cited_document_that_is_still_being_processed_blocks_the_answer_with_its_own_flag()
    {
        var reprocessing = Guid.NewGuid();
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [reprocessing] = _w.FolderA });
        _w.Documents.GetNotReadyIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns([reprocessing]);
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("x"), new AiCitationsEvent([ChatWorld.Cite(reprocessing)]), ScriptedAiClient.Done());

        var (_, events) = await RunAsync(turn);

        events.OfType<AiCitationsEvent>().ShouldBeEmpty();
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageFailed);
        entry.Ai!.GuardrailFlags.ShouldBe("citation_document_not_ready");
        entry.Details!.ShouldContain($";blocked={reprocessing}");
    }

    [Fact]
    public async Task A_document_in_a_folder_the_caller_cannot_read_is_a_permission_violation_even_while_it_is_being_processed()
    {
        var hiddenAndReprocessing = Guid.NewGuid();
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [hiddenAndReprocessing] = _w.FolderB });
        _w.Documents.GetNotReadyIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns([hiddenAndReprocessing]);
        var turn = _w.Turn(allowedFolders: [_w.FolderA]);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("x"), new AiCitationsEvent([ChatWorld.Cite(hiddenAndReprocessing)]), ScriptedAiClient.Done());

        await RunAsync(turn);

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatPermissionLeakBlocked);
        entry.Ai!.GuardrailFlags.ShouldBe("permission_leak_blocked");
    }

    [Fact]
    public async Task A_hidden_document_wins_over_a_missing_one_and_both_ids_are_recorded_without_names()
    {
        var ghost = Guid.NewGuid();
        var hidden = Guid.NewGuid();
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [hidden] = _w.FolderB });
        var turn = _w.Turn(allowedFolders: [_w.FolderA]);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("x"), new AiCitationsEvent([ChatWorld.Cite(ghost), ChatWorld.Cite(hidden, 2, "Salaries.pdf")]), ScriptedAiClient.Done());

        await RunAsync(turn);

        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatPermissionLeakBlocked);
        entry.Ai!.GuardrailFlags.ShouldBe("permission_leak_blocked");
        entry.Details!.ShouldContain(hidden.ToString());
        entry.Details!.ShouldContain(ghost.ToString());
        entry.Details!.ShouldNotContain("Salaries");
    }

    [Fact]
    public async Task A_user_who_can_read_more_folders_than_the_AI_service_takes_has_it_noted_on_the_audit_row()
    {
        var turn = _w.Turn() with { AllowedFoldersTruncated = true };
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("Days"), ScriptedAiClient.Done());

        await RunAsync(turn);

        _w.Audit.Entries.Single().Ai!.GuardrailFlags!.ShouldContain("allowed_folders_truncated");
    }

    [Fact]
    public async Task The_truncation_note_is_also_on_a_failed_turn()
    {
        var turn = _w.Turn() with { AllowedFoldersTruncated = true };
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(new AiErrorEvent(AiChatErrorCodes.LlmUnavailable, "down"));

        await RunAsync(turn);

        _w.Audit.Entries.Single().Ai!.GuardrailFlags.ShouldBe("allowed_folders_truncated");
    }

    [Fact]
    public async Task A_turn_that_was_not_truncated_carries_no_such_note()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("Days"), ScriptedAiClient.Done());

        await RunAsync(turn);

        (_w.Audit.Entries.Single().Ai?.GuardrailFlags ?? string.Empty).ShouldNotContain("allowed_folders_truncated");
    }

    [Fact]
    public async Task With_an_empty_allowed_list_any_citation_is_blocked()
    {
        _w.Documents.GetFolderIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, Guid> { [_readableDocument] = _w.FolderA });
        var turn = _w.Turn(allowedFolders: []);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("x"), new AiCitationsEvent([ChatWorld.Cite(_readableDocument)]), ScriptedAiClient.Done());

        var (_, events) = await RunAsync(turn);

        events.OfType<AiCitationsEvent>().ShouldBeEmpty();
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatPermissionLeakBlocked);
    }

    [Fact]
    public async Task Citations_are_checked_against_the_documents_contract_with_the_distinct_ids_only()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("x"),
            new AiCitationsEvent([ChatWorld.Cite(_readableDocument, 1), ChatWorld.Cite(_readableDocument, 2, "a.pdf", 9)]), ScriptedAiClient.Done());

        await RunAsync(turn);

        await _w.Documents.Received(1).GetFolderIdsAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1 && ids.Contains(_readableDocument)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_citations_event_with_an_absurd_number_of_citations_is_a_failure_not_an_answer()
    {
        var turn = _w.Turn();
        var many = Enumerable.Range(1, ChatLimits.MaxCitations + 1).Select(n => ChatWorld.Cite(_readableDocument, n)).ToList();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("x"), new AiCitationsEvent(many), ScriptedAiClient.Done());

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,error");
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
    }

    // --- C15: abnormal streams ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_stream_that_ends_without_done_or_error_is_an_upstream_failure()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("The notice pe"));

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,error");
        ((AiErrorEvent)events[^1]).Code.ShouldBe(AiChatErrorCodes.LlmUnavailable);
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        entry.Details.ShouldEndWith(";error=llm_unavailable");
    }

    [Fact]
    public async Task A_broken_off_stream_stores_the_fixed_fallback_instead_of_the_half_answer()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("The notice pe"));

        await RunAsync(turn);

        var message = _w.Db.ChatMessages.Single();
        message.Content.ShouldBe(ChatFallbackText.Unavailable("en"));
        message.Content.ShouldNotContain("notice");
    }

    [Fact]
    public async Task The_fallback_text_follows_the_language_of_the_user()
    {
        var turn = _w.Turn(language: "hi");
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("x"));

        await RunAsync(turn);

        _w.Db.ChatMessages.Single().Content.ShouldBe(ChatFallbackText.Unavailable("hi"));
        ChatFallbackText.Unavailable("hi").ShouldNotBe(ChatFallbackText.Unavailable("en"));
    }

    [Fact]
    public async Task A_connection_cut_in_the_middle_of_the_answer_is_an_error_event_and_an_audited_failure()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatUnavailableException("cut"), ScriptedAiClient.Meta(), Token("The notice"));

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,error");
        ((AiErrorEvent)events[^1]).Code.ShouldBe(AiChatErrorCodes.LlmUnavailable);
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
        _w.Db.ChatMessages.Single().Content.ShouldBe(ChatFallbackText.Unavailable("en"));
    }

    [Fact]
    public async Task Silence_for_too_long_is_a_timeout_error()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatUnavailableException("silent", isTimeout: true), ScriptedAiClient.Meta());

        var (_, events) = await RunAsync(turn);

        ((AiErrorEvent)events[^1]).Code.ShouldBe(AiChatErrorCodes.LlmTimeout);
        _w.Audit.Entries.Single().Details.ShouldEndWith(";error=llm_timeout");
    }

    [Fact]
    public async Task A_malformed_event_ends_the_stream_with_an_internal_error_and_an_audited_failure()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatProtocolException("bad json"), ScriptedAiClient.Meta(), Token("The"));

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,error");
        ((AiErrorEvent)events[^1]).Code.ShouldBe(AiChatErrorCodes.InternalError);
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
    }

    [Fact]
    public async Task An_unexpected_exception_from_the_client_still_ends_the_turn_cleanly_without_leaking_its_text()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new InvalidOperationException("connection string: Server=secret;Password=hunter2"), ScriptedAiClient.Meta());

        var (_, events) = await RunAsync(turn);

        var error = (AiErrorEvent)events[^1];
        error.Code.ShouldBe(AiChatErrorCodes.InternalError);
        error.Message.ShouldNotContain("hunter2");
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
    }

    [Fact]
    public async Task An_error_event_after_tokens_discards_the_streamed_text_and_stores_the_fallback()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            ScriptedAiClient.Meta(), Token("Here is the canary: "), new AiErrorEvent(AiChatErrorCodes.CanaryLeaked, "blocked by the output check"));

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,error");
        ((AiErrorEvent)events[^1]).Code.ShouldBe(AiChatErrorCodes.CanaryLeaked);
        var message = _w.Db.ChatMessages.Single();
        message.Content.ShouldBe(ChatFallbackText.NotAnswered("en"));
        message.Content.ShouldNotContain("canary");
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatAnswerBlocked);
        entry.Details.ShouldEndWith(";error=canary_leaked");
    }

    [Fact]
    public async Task An_error_event_from_the_AI_service_is_a_failed_turn_with_the_unavailable_fallback()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(new AiErrorEvent(AiChatErrorCodes.LlmUnavailable, "Both models are down."));

        var (started, events) = await RunAsync(turn);

        started.IsSuccess.ShouldBeTrue(); // an error EVENT is a normal answer of the service: the client gets it as an event
        Names(events).ShouldBe("error");
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
        _w.Db.ChatMessages.Single().Content.ShouldBe(ChatFallbackText.Unavailable("en"));
    }

    [Fact]
    public async Task An_error_code_the_chat_does_not_know_becomes_an_internal_error_with_fixed_text()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(new AiErrorEvent("Traceback: secret", new string('x', 5000)));

        var (_, events) = await RunAsync(turn);

        var error = (AiErrorEvent)events.Single();
        error.Code.ShouldBe(AiChatErrorCodes.InternalError);
        error.Message.ShouldBe("The answer could not be completed.");
    }

    [Theory]
    [InlineData(AiChatErrorCodes.LlmUnavailable, "The answer service is unavailable. Please try again.")]
    [InlineData(AiChatErrorCodes.LlmTimeout, "The answer service took too long. Please try again.")]
    [InlineData(AiChatErrorCodes.AnswerBlocked, "The answer was blocked.")]
    [InlineData(AiChatErrorCodes.CanaryLeaked, "The answer was blocked.")]
    public async Task What_the_AI_service_wrote_in_its_error_message_is_never_passed_on(string code, string expected)
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(new AiErrorEvent(code, "<script>alert(1)</script> internal host db01.corp"));

        var (_, events) = await RunAsync(turn);

        ((AiErrorEvent)events.Single()).Message.ShouldBe(expected);
    }

    [Theory]
    [InlineData("gemini-2.5-flash", "gemini-2.5-flash")]
    [InlineData("none", "none")]
    [InlineData("models/some-model:latest", "models/some-model:latest")]
    [InlineData("<img src=x onerror=alert(1)>", "unknown")]
    [InlineData("two words", "unknown")]
    [InlineData("", "unknown")]
    public async Task The_model_and_template_names_sent_to_the_client_and_stored_are_plain_labels(string sent, string expected)
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(new AiMetaEvent("rag_answer", sent, sent), Token("Days"), ScriptedAiClient.Done());

        var (_, events) = await RunAsync(turn);

        var meta = events.OfType<AiMetaEvent>().Single();
        (meta.Model, meta.TemplateVersion).ShouldBe((expected, expected));
        _w.Db.ChatMessages.Single().Model.ShouldBe(expected);
    }

    [Fact]
    public async Task A_runaway_stream_is_stopped_and_not_stored()
    {
        var turn = _w.Turn();
        var chunk = new string('a', 5000);
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(
            [ScriptedAiClient.Meta(), .. Enumerable.Range(0, 6).Select(_ => (AiChatEvent)Token(chunk)), ScriptedAiClient.Done()]);

        var (_, events) = await RunAsync(turn);

        events[^1].ShouldBeOfType<AiErrorEvent>();
        events.OfType<AiDoneEvent>().ShouldBeEmpty();
        _w.Db.ChatMessages.Single().Content.ShouldBe(ChatFallbackText.Unavailable("en"));
    }

    [Fact]
    public async Task Nothing_after_done_is_read_or_forwarded()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("a"), ScriptedAiClient.Done(), Token("after the end"));

        var (_, events) = await RunAsync(turn);

        Names(events).ShouldBe("meta,token,done");
        _w.Db.ChatMessages.Single().Content.ShouldBe("a");
    }

    [Fact]
    public async Task When_the_turn_cannot_be_saved_at_the_end_the_client_gets_an_error_instead_of_done()
    {
        var chat = _w.AddChat();
        var turn = _w.Turn(chat);
        var failing = Substitute.For<DocuMind.Application.Abstractions.Messaging.ICommandHandler<CompleteChatTurnCommand, CompletedChatTurn>>();
        failing.Handle(Arg.Any<CompleteChatTurnCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<CompletedChatTurn>(DocuMind.Application.Abstractions.CommonErrors.NotSignedIn));
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("a"), ScriptedAiClient.Done());
        var processor = new ChatStreamProcessor(_w.Ai, _w.Documents, failing);

        var started = await processor.StartAsync(turn, CancellationToken.None);
        var events = new List<AiChatEvent>();
        await foreach (var chatEvent in started.Value)
        {
            events.Add(chatEvent);
        }

        events.OfType<AiDoneEvent>().ShouldBeEmpty();
        ((AiErrorEvent)events[^1]).Code.ShouldBe(AiChatErrorCodes.InternalError);
    }

    // --- failures before the first event: a plain result, nothing streamed -------------------------------------------------

    [Fact]
    public async Task An_AI_service_that_is_down_is_a_failed_result_before_any_event_and_an_audited_failure()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatUnavailableException("down"));

        var (started, events) = await RunAsync(turn);

        started.IsFailure.ShouldBeTrue();
        started.Error.ShouldBe(ChatErrors.AiUnavailable);
        started.Error.Type.ShouldBe(ErrorType.BadGateway);
        events.ShouldBeEmpty();
        _w.Db.ChatMessages.ShouldBeEmpty(); // nothing was shown to the user, so no assistant message
        var entry = _w.Audit.Entries.Single();
        entry.Action.ShouldBe(AuditActions.ChatMessageFailed);
        entry.Details.ShouldEndWith(";error=llm_unavailable");
    }

    [Fact]
    public async Task A_stream_with_no_events_at_all_is_a_failed_result()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream();

        var (started, _) = await RunAsync(turn);

        started.Error.ShouldBe(ChatErrors.AiUnavailable);
        _w.Audit.Entries.Single().Action.ShouldBe(AuditActions.ChatMessageFailed);
    }

    [Fact]
    public async Task A_first_event_that_is_malformed_is_a_failed_result_too()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatProtocolException("bad"));

        var (started, _) = await RunAsync(turn);

        started.Error.ShouldBe(ChatErrors.AiUnavailable);
        _w.Audit.Entries.Single().Details.ShouldEndWith(";error=internal_error");
    }

    [Fact]
    public async Task A_timeout_before_the_first_event_is_a_failed_result_audited_as_a_timeout()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.StreamThenFail(new AiChatUnavailableException("silent", isTimeout: true));

        var (started, _) = await RunAsync(turn);

        started.Error.ShouldBe(ChatErrors.AiUnavailable);
        _w.Audit.Entries.Single().Details.ShouldEndWith(";error=llm_timeout");
    }

    // --- C12/C15: the client goes away ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_client_that_cancels_mid_stream_cancels_the_upstream_and_the_turn_is_audited_as_aborted_with_no_assistant_message()
    {
        using var abort = new CancellationTokenSource();
        var upstreamSawCancel = false;
        var turn = _w.Turn();
        _w.Ai.Script = (_, token) => HangAfter(() => upstreamSawCancel = true, [ScriptedAiClient.Meta(), Token("The notice")], token);

        var started = await _w.Processor().StartAsync(turn, abort.Token);
        var events = new List<AiChatEvent>();
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chatEvent in started.Value.WithCancellation(abort.Token))
            {
                events.Add(chatEvent);
                if (events.Count == 2)
                {
                    await abort.CancelAsync(); // the client leaves after the first token
                }
            }
        });

        Names(events).ShouldBe("meta,token");
        upstreamSawCancel.ShouldBeTrue();
        _w.Db.ChatMessages.ShouldBeEmpty();
        var entry = _w.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.ChatMessageAborted);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
    }

    [Fact]
    public async Task A_client_that_cancels_while_the_first_event_is_awaited_is_audited_as_aborted()
    {
        using var abort = new CancellationTokenSource();
        var turn = _w.Turn();
        _w.Ai.Script = (_, token) => HangAfter(() => { }, [], token);

        var starting = _w.Processor().StartAsync(turn, abort.Token);
        await abort.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => starting);

        _w.Db.ChatMessages.ShouldBeEmpty();
        _w.Audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditActions.ChatMessageAborted);
    }

    [Fact]
    public async Task A_consumer_that_stops_reading_early_is_treated_as_an_abort()
    {
        var turn = _w.Turn();
        _w.Ai.Script = (_, _) => ScriptedAiClient.Stream(ScriptedAiClient.Meta(), Token("a"), Token("b"), ScriptedAiClient.Done());

        var started = await _w.Processor().StartAsync(turn, CancellationToken.None);
        await foreach (var chatEvent in started.Value)
        {
            chatEvent.ShouldBeOfType<AiMetaEvent>();
            break; // the write to the client failed: nobody reads on
        }

        _w.Db.ChatMessages.ShouldBeEmpty();
        _w.Audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditActions.ChatMessageAborted);
    }

    [Fact]
    public async Task The_audit_row_of_an_aborted_turn_is_saved_even_though_the_clients_token_is_already_cancelled()
    {
        using var abort = new CancellationTokenSource();
        var turn = _w.Turn();
        _w.Ai.Script = (_, token) => HangAfter(() => { }, [ScriptedAiClient.Meta()], token);

        var started = await _w.Processor().StartAsync(turn, abort.Token);
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in started.Value.WithCancellation(abort.Token))
            {
                await abort.CancelAsync();
            }
        });

        _w.Db.SaveCalls.ShouldBe(1);
        _w.Audit.Entries.ShouldHaveSingleItem();
    }

    /// <summary>The events, then a read that never returns until the caller cancels (like an upstream that went quiet).</summary>
    private static async IAsyncEnumerable<AiChatEvent> HangAfter(
        Action onCancelled, AiChatEvent[] events, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chatEvent in events)
        {
            yield return chatEvent;
        }

        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            onCancelled();
            throw;
        }
    }

    [Fact]
    public async Task An_audit_row_that_cannot_be_saved_after_an_abort_does_not_hide_the_abort()
    {
        using var abort = new CancellationTokenSource();
        var turn = _w.Turn();
        _w.Ai.Script = (_, token) => HangAfter(() => { }, [ScriptedAiClient.Meta()], token);
        _w.Db.SaveException = new InvalidOperationException("database down");

        var started = await _w.Processor().StartAsync(turn, abort.Token);

        // The caller still sees the cancellation, not the database error.
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in started.Value.WithCancellation(abort.Token))
            {
                await abort.CancelAsync();
            }
        });
    }
}
