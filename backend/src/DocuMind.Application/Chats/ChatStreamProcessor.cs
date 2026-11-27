using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Documents;
using DocuMind.Domain.Chats;
using DocuMind.Domain.Common;

namespace DocuMind.Application.Chats;

/// <summary>
/// Sits between the AI service and the client (ADR-010, ADR-011). It forwards the events of the answer as they arrive and decides
/// what the turn leaves behind: the assistant message and the audit row, saved together by <see cref="CompleteChatTurnCommand"/>.
/// <list type="bullet">
/// <item>The AI service is not the only gate: every cited document must sit in a folder the caller may read, checked here through
/// the Documents contract. A violation replaces the stream with an <c>error</c>, the fixed fallback text is stored and the turn is
/// audited as <c>chat.permission_leak_blocked</c>.</item>
/// <item>A stream that ends without <c>done</c> or <c>error</c>, is cut, or sends something that is not the contract is an upstream
/// failure: an <c>error</c> event for the client and an audited failure.</item>
/// <item>After an <c>error</c> that follows streamed tokens the streamed text is NOT stored: the fixed fallback is.</item>
/// <item>A client that goes away cancels the upstream call; the turn is audited as aborted, no assistant message is stored.</item>
/// <item>The <c>memory</c> and <c>summary</c> events (M5) are for the chat only: the first of each is kept, none is ever forwarded, and
/// they are handed to <see cref="CompleteChatTurnCommand"/> only when the turn is <see cref="ChatTurnOutcome.Answered"/>.</item>
/// <item>The <c>tool</c> events (M6) ARE forwarded, but only the plain ones: a name of 1 to 40 lowercase letters and underscores and one of
/// the four statuses, at most <see cref="ChatLimits.MaxToolEvents"/> per turn. What passes is also written into the turn's audit row
/// (<c>ToolCallsJson</c>: name and last status of each call), whatever the outcome. The context token is in none of it.</item>
/// </list>
/// </summary>
public sealed partial class ChatStreamProcessor(
    IAiChatClient ai,
    IDocumentCatalog documents,
    ICommandHandler<CompleteChatTurnCommand, CompletedChatTurn> complete)
{
    /// <summary>How long the audit row of a broken-off turn may take to save when the client's own token is already cancelled.</summary>
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);

    private const int MaxFlags = 20;
    private const string PermissionLeakFlag = "permission_leak_blocked";
    private const string CitationDocumentMissingFlag = "citation_document_missing";
    private const string CitationDocumentNotReadyFlag = "citation_document_not_ready";
    private const string AllowedFoldersTruncatedFlag = "allowed_folders_truncated";
    private const string UnknownLabel = "unknown";

    [GeneratedRegex("^[a-z0-9_.-]{1,50}$")]
    private static partial Regex SafeName();

    [GeneratedRegex("^[A-Za-z0-9_.:/-]{1,100}$")]
    private static partial Regex SafeLabelPattern();

    [GeneratedRegex(@"\A[a-z_]{1,40}\z")]
    private static partial Regex SafeToolName();

    /// <summary>
    /// Calls the AI service and waits for the first event. A failure up to that point is returned as a result (the caller answers
    /// 502 and nothing has been written to the client); after it the returned events are the answer.
    /// </summary>
    public async Task<Result<IAsyncEnumerable<AiChatEvent>>> StartAsync(ChatTurn turn, CancellationToken cancellationToken)
    {
        var upstream = new Cursor(ai.StreamAsync(turn.Request, cancellationToken).GetAsyncEnumerator(cancellationToken));
        var handedOver = false;
        try
        {
            var first = await NextAsync(upstream, cancellationToken);
            if (first.Event is not null)
            {
                upstream.PushBack(first.Event);
                handedOver = true;
                return Result.Success(RunAsync(turn, upstream, cancellationToken));
            }

            // Nothing was written to the client yet: the turn ends here, audited, with no assistant message (there is no answer
            // to show and the client gets a plain 502).
            await FinishAsync(turn, new Run(), ChatTurnOutcome.Failed, answerText: null, done: null, SafeCode(first.FailureCode), [], CancellationToken.None);
            return Result.Failure<IAsyncEnumerable<AiChatEvent>>(ChatErrors.AiUnavailable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await SettleAbortedAsync(turn, new Run());
            throw;
        }
        finally
        {
            if (!handedOver)
            {
                await upstream.DisposeAsync();
            }
        }
    }

    private async IAsyncEnumerable<AiChatEvent> RunAsync(
        ChatTurn turn, Cursor upstream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var run = new Run();
        var readable = turn.Request.AllowedFolderIds.ToHashSet();
        var language = turn.Request.User.Language;
        var settled = false;

        try
        {
            await using var disposeUpstream = upstream;
            while (true)
            {
                var step = await NextAsync(upstream, cancellationToken);
                if (step.Event is null)
                {
                    // Cut, timed out, malformed, or simply ended without done or error.
                    var failure = SafeCode(step.FailureCode);
                    await FinishAsync(turn, run, ChatTurnOutcome.Failed, ChatFallbackText.Unavailable(language), null, failure, [], CancellationToken.None);
                    settled = true;
                    yield return new AiErrorEvent(failure, ErrorText(failure));
                    yield break;
                }

                switch (step.Event)
                {
                    case AiMetaEvent meta:
                        // Only plain labels get through: they are shown to the client and stored with the message.
                        var safeMeta = new AiMetaEvent(SafeLabel(meta.Intent), SafeLabel(meta.Model), SafeLabel(meta.TemplateVersion));
                        run.Meta = safeMeta;
                        yield return safeMeta;
                        break;

                    case AiTokenEvent token:
                        run.Answer.Append(token.Text);
                        if (run.Answer.Length > ChatLimits.MaxAnswerLength)
                        {
                            // A runaway stream is not an answer. Not stored, not forwarded further.
                            await FinishAsync(turn, run, ChatTurnOutcome.Failed, ChatFallbackText.Unavailable(language), null, AiChatErrorCodes.InternalError, [], CancellationToken.None);
                            settled = true;
                            yield return new AiErrorEvent(AiChatErrorCodes.InternalError, ErrorText(AiChatErrorCodes.InternalError));
                            yield break;
                        }

                        yield return token;
                        break;

                    case AiCitationsEvent citations:
                        if (citations.Citations.Count + run.Citations.Count > ChatLimits.MaxCitations)
                        {
                            await FinishAsync(turn, run, ChatTurnOutcome.Failed, ChatFallbackText.Unavailable(language), null, AiChatErrorCodes.InternalError, [], CancellationToken.None);
                            settled = true;
                            yield return new AiErrorEvent(AiChatErrorCodes.InternalError, ErrorText(AiChatErrorCodes.InternalError));
                            yield break;
                        }

                        var check = await CheckCitationsAsync(citations.Citations, readable, cancellationToken);
                        if (!check.AllReadable)
                        {
                            // The citations event is NOT forwarded. Text that was already streamed cannot be recalled, which is why
                            // an error after tokens means "discard what was streamed". A document in a folder the caller may not read
                            // is a permission violation and wins; a document that does not exist is a broken answer, not an attack.
                            var leaked = check.Unreadable.Count > 0;
                            await FinishAsync(
                                turn,
                                run,
                                leaked ? ChatTurnOutcome.PermissionLeakBlocked : ChatTurnOutcome.Failed,
                                ChatFallbackText.NotAnswered(language),
                                null,
                                AiChatErrorCodes.AnswerBlocked,
                                [leaked ? PermissionLeakFlag : check.Missing.Count > 0 ? CitationDocumentMissingFlag : CitationDocumentNotReadyFlag],
                                CancellationToken.None,
                                [.. check.Unreadable, .. check.Missing, .. check.NotReady]);
                            settled = true;
                            yield return new AiErrorEvent(AiChatErrorCodes.AnswerBlocked, ErrorText(AiChatErrorCodes.AnswerBlocked));
                            yield break;
                        }

                        run.Citations.AddRange(citations.Citations);
                        yield return citations;
                        break;

                    case AiToolEvent tool:
                        // Forwarded (unlike memory and summary), but the AI service is trusted, not blindly: only a plain name, a known
                        // status and at most a dozen per turn get through. The rest is dropped, and the turn goes on.
                        if (run.ToolEvents < ChatLimits.MaxToolEvents && SafeToolName().IsMatch(tool.Name ?? string.Empty) && ToolEventStatuses.IsKnown(tool.Status))
                        {
                            run.ToolEvents++;
                            run.NoteTool(tool);
                            yield return tool;
                        }

                        break;

                    case AiMemoryEvent memory:
                        // Consumed here, never forwarded. At most one per turn: a second one is ignored.
                        // Over-long text is ignored (plan N4), never a failure after the answer was streamed.
                        if (!run.HasMemory && memory.Text is { Length: <= ChatLimits.MaxMemoryEventLength })
                        {
                            run.HasMemory = true;
                            run.MemoryText = memory.Text;
                        }

                        break;

                    case AiSummaryEvent summary:
                        if (!run.HasSummary && summary.Text is { Length: <= Chat.MaxSummaryLength })
                        {
                            run.HasSummary = true;
                            run.Summary = summary.Text;
                            // The live window stays out of the summary whatever the AI service says.
                            var coverable = Math.Max(0, turn.Request.History.Messages.Count - ChatLimits.LiveWindowMessages);
                            run.SummaryCoversMessages = Math.Clamp(summary.CoversMessages, 0, coverable);
                        }

                        break;

                    case AiDoneEvent done:
                        {
                            var flags = SafeFlags(done.GuardrailFlags);
                            var outcome = flags.Contains(GuardrailFlagNames.Refused) || flags.Contains(GuardrailFlagNames.OutOfScope)
                                    || flags.Contains(GuardrailFlagNames.InputHarmful) ? ChatTurnOutcome.Refused
                                : flags.Contains(GuardrailFlagNames.NoRelevantChunks) ? ChatTurnOutcome.NoRelevantChunks
                                : ChatTurnOutcome.Answered;
                            var saved = await FinishAsync(turn, run, outcome, run.Answer.ToString(), done, null, flags, CancellationToken.None);
                            settled = true;
                            if (saved.IsFailure)
                            {
                                yield return new AiErrorEvent(AiChatErrorCodes.InternalError, ErrorText(AiChatErrorCodes.InternalError));
                                yield break;
                            }

                            yield return done with { MessageId = saved.Value.MessageId, GuardrailFlags = flags };
                            yield break;
                        }

                    case AiErrorEvent error:
                        {
                            // After streamed tokens this means: discard them. The fixed fallback is stored instead of the streamed text.
                            var code = KnownCode(error.Code);
                            var blocked = code is AiChatErrorCodes.AnswerBlocked or AiChatErrorCodes.CanaryLeaked;
                            await FinishAsync(
                                turn, run, blocked ? ChatTurnOutcome.AnswerBlocked : ChatTurnOutcome.Failed,
                                blocked ? ChatFallbackText.NotAnswered(language) : ChatFallbackText.Unavailable(language),
                                null, code, [], CancellationToken.None);
                            settled = true;
                            yield return new AiErrorEvent(code, ErrorText(code));
                            yield break;
                        }

                    default:
                        break; // an event this version does not know (the contract may grow): ignored
                }
            }
        }
        finally
        {
            if (!settled)
            {
                // The client went away (the token was cancelled, or the consumer stopped reading): no assistant message, but the
                // turn is audited. The client's token is already cancelled, so the audit row gets its own short one.
                await SettleAbortedAsync(turn, run);
            }
        }
    }

    /// <summary>The next event, or why there is none. A cancellation by the client is NOT a step: it propagates.</summary>
    private static async Task<Step> NextAsync(Cursor upstream, CancellationToken cancellationToken)
    {
        try
        {
            return await upstream.MoveNextAsync()
                ? new Step(upstream.Current, null)
                : new Step(null, AiChatErrorCodes.LlmUnavailable); // ended without done or error
        }
        catch (AiChatUnavailableException exception)
        {
            return new Step(null, exception.IsTimeout ? AiChatErrorCodes.LlmTimeout : AiChatErrorCodes.LlmUnavailable);
        }
        catch (AiChatProtocolException)
        {
            return new Step(null, AiChatErrorCodes.InternalError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The port promises typed failures; anything else it throws must still end the turn cleanly (audited), not break the stream.
        catch (Exception)
#pragma warning restore CA1031
        {
            return new Step(null, AiChatErrorCodes.InternalError);
        }
    }

    /// <summary>
    /// Which cited documents the caller may not rely on. Fail closed either way (the citations are not forwarded), but the two cases
    /// are told apart for the audit trail: <c>Unreadable</c> exists in a folder the caller cannot read, whatever its status (a
    /// permission violation, and it wins); <c>Missing</c> is not known at all (deleted meanwhile, or an id the AI service made up);
    /// <c>NotReady</c> is readable but being processed or failed, so its chunks may be stale or partial.
    /// </summary>
    private async Task<CitationCheck> CheckCitationsAsync(IReadOnlyList<AiCitation> citations, HashSet<Guid> readable, CancellationToken cancellationToken)
    {
        var ids = citations.Select(c => c.DocumentId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return new CitationCheck([], [], []);
        }

        var folders = await documents.GetFolderIdsAsync(ids, cancellationToken);
        var missing = ids.Where(id => !folders.ContainsKey(id)).ToList();
        var unreadable = ids.Where(id => folders.TryGetValue(id, out var folderId) && !readable.Contains(folderId)).ToList();
        var notReady = (await documents.GetNotReadyIdsAsync(ids, cancellationToken)).Where(id => !unreadable.Contains(id)).ToList();
        return new CitationCheck(missing, unreadable, notReady);
    }

    private Task<Result<CompletedChatTurn>> FinishAsync(
        ChatTurn turn,
        Run run,
        ChatTurnOutcome outcome,
        string? answerText,
        AiDoneEvent? done,
        string? errorCode,
        IReadOnlyList<string> flags,
        CancellationToken cancellationToken,
        IReadOnlyList<Guid>? blockedDocumentIds = null) =>
        complete.Handle(
            new CompleteChatTurnCommand(
                turn.ChatId,
                outcome,
                turn.StartedAt,
                answerText,
                run.Citations,
                run.Meta?.Intent,
                run.Meta?.Model,
                run.Meta?.TemplateVersion,
                done?.TokensIn,
                done?.TokensOut,
                done?.FallbackUsed ?? false,
                turn.AllowedFoldersTruncated && !flags.Contains(AllowedFoldersTruncatedFlag) ? [AllowedFoldersTruncatedFlag, .. flags] : flags,
                errorCode,
                blockedDocumentIds)
            {
                // What the AI service asked for only counts when the turn succeeded: a failed, blocked or refused turn changes nothing.
                MemoryText = outcome == ChatTurnOutcome.Answered ? run.MemoryText : null,
                Summary = outcome == ChatTurnOutcome.Answered ? run.Summary : null,
                SummaryCoversMessages = outcome == ChatTurnOutcome.Answered ? run.SummaryCoversMessages : 0,
                SummaryBase = turn.SummaryBase,
                SkippedMessages = turn.SkippedMessages,
                ToolCallsJson = run.ToolCallsJson(),
            },
            cancellationToken);

    private async Task SettleAbortedAsync(ChatTurn turn, Run run)
    {
        using var timeout = new CancellationTokenSource(SettleTimeout);
        try
        {
            await FinishAsync(turn, run, ChatTurnOutcome.Aborted, null, null, null, [], timeout.Token);
        }
#pragma warning disable CA1031 // The turn is already being abandoned; failing to audit that must not hide why.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static string SafeCode(string? code) => code is not null && SafeName().IsMatch(code) ? code : AiChatErrorCodes.InternalError;

    private static string KnownCode(string? code) => code switch
    {
        AiChatErrorCodes.LlmUnavailable or AiChatErrorCodes.LlmTimeout or AiChatErrorCodes.AnswerBlocked
            or AiChatErrorCodes.CanaryLeaked or AiChatErrorCodes.InternalError => code,
        _ => AiChatErrorCodes.InternalError,
    };

    /// <summary>
    /// The text that goes with an error code. Fixed here: whatever the AI service wrote in its own <c>message</c> is never passed on
    /// (it could carry anything, and the client only needs to know what kind of failure it was).
    /// </summary>
    private static string ErrorText(string code) => code switch
    {
        AiChatErrorCodes.LlmUnavailable => "The answer service is unavailable. Please try again.",
        AiChatErrorCodes.LlmTimeout => "The answer service took too long. Please try again.",
        AiChatErrorCodes.AnswerBlocked or AiChatErrorCodes.CanaryLeaked => "The answer was blocked.",
        _ => "The answer could not be completed.",
    };

    /// <summary>A model, intent or template name: letters, digits and <c>._:/-</c> only, short. Anything else becomes "unknown".</summary>
    private static string SafeLabel(string? value) => value is not null && SafeLabelPattern().IsMatch(value) ? value : UnknownLabel;

    /// <summary>Flag names are recorded and sent on, so only plain names get through (the AI service is trusted, not blindly).</summary>
    private static List<string> SafeFlags(IReadOnlyList<string>? flags) =>
        (flags ?? []).Where(flag => flag is not null && SafeName().IsMatch(flag)).Distinct().Take(MaxFlags).ToList();

    private sealed record Step(AiChatEvent? Event, string? FailureCode);

    private sealed record CitationCheck(IReadOnlyList<Guid> Missing, IReadOnlyList<Guid> Unreadable, IReadOnlyList<Guid> NotReady)
    {
        public bool AllReadable => Missing.Count == 0 && Unreadable.Count == 0 && NotReady.Count == 0;
    }

    /// <summary>What a turn has collected so far.</summary>
    private sealed class Run
    {
        public StringBuilder Answer { get; } = new();

        public List<AiCitation> Citations { get; } = [];

        public AiMetaEvent? Meta { get; set; }

        public bool HasMemory { get; set; }

        public string? MemoryText { get; set; }

        public bool HasSummary { get; set; }

        public string? Summary { get; set; }

        public int SummaryCoversMessages { get; set; }

        /// <summary>How many <c>tool</c> events were passed on so far.</summary>
        public int ToolEvents { get; set; }

        private List<(string Name, string Status)> Tools { get; } = [];

        /// <summary>A <c>running</c> event starts a call; any other status ends the latest call of that name that is still running (or stands alone).</summary>
        public void NoteTool(AiToolEvent tool)
        {
            if (tool.Status != ToolEventStatuses.Running)
            {
                var open = Tools.FindLastIndex(t => t.Name == tool.Name && t.Status == ToolEventStatuses.Running);
                if (open >= 0)
                {
                    Tools[open] = (tool.Name, tool.Status);
                    return;
                }
            }

            Tools.Add((tool.Name, tool.Status));
        }

        /// <summary><c>[{"tool","status"}]</c>, or null when no tool was used. At most 12 entries of at most 40 plain characters: it always fits the audit column.</summary>
        public string? ToolCallsJson() =>
            Tools.Count == 0 ? null : JsonSerializer.Serialize(Tools.Select(t => new { tool = t.Name, status = t.Status }), ChatJson.Options);
    }

    /// <summary>The upstream enumerator with its first event already read (so a failure before it could still be a 502).</summary>
    private sealed class Cursor(IAsyncEnumerator<AiChatEvent> enumerator) : IAsyncDisposable
    {
        private AiChatEvent? _pending;

        public AiChatEvent Current { get; private set; } = null!;

        /// <summary>Hands an event that was already read back, so the next <see cref="MoveNextAsync"/> returns it again.</summary>
        public void PushBack(AiChatEvent pending) => _pending = pending;

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_pending is not null)
            {
                Current = _pending;
                _pending = null;
                return true;
            }

            if (!await enumerator.MoveNextAsync())
            {
                return false;
            }

            Current = enumerator.Current;
            return true;
        }

        public ValueTask DisposeAsync() => enumerator.DisposeAsync();
    }
}
