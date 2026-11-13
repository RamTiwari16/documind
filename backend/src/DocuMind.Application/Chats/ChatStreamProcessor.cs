using System.Runtime.CompilerServices;
using System.Text;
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
    private const int MaxErrorMessageLength = 300;
    private const string PermissionLeakFlag = "permission_leak_blocked";

    [GeneratedRegex("^[a-z0-9_.-]{1,50}$")]
    private static partial Regex SafeName();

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
                    yield return new AiErrorEvent(failure, "The answer could not be completed.");
                    yield break;
                }

                switch (step.Event)
                {
                    case AiMetaEvent meta:
                        run.Meta = meta;
                        yield return meta;
                        break;

                    case AiTokenEvent token:
                        run.Answer.Append(token.Text);
                        if (run.Answer.Length > ChatLimits.MaxAnswerLength)
                        {
                            // A runaway stream is not an answer. Not stored, not forwarded further.
                            await FinishAsync(turn, run, ChatTurnOutcome.Failed, ChatFallbackText.Unavailable(language), null, AiChatErrorCodes.InternalError, [], CancellationToken.None);
                            settled = true;
                            yield return new AiErrorEvent(AiChatErrorCodes.InternalError, "The answer could not be completed.");
                            yield break;
                        }

                        yield return token;
                        break;

                    case AiCitationsEvent citations:
                        if (citations.Citations.Count + run.Citations.Count > ChatLimits.MaxCitations)
                        {
                            await FinishAsync(turn, run, ChatTurnOutcome.Failed, ChatFallbackText.Unavailable(language), null, AiChatErrorCodes.InternalError, [], CancellationToken.None);
                            settled = true;
                            yield return new AiErrorEvent(AiChatErrorCodes.InternalError, "The answer could not be completed.");
                            yield break;
                        }

                        if (!await AllReadableAsync(citations.Citations, readable, cancellationToken))
                        {
                            // The citations event is NOT forwarded. Text that was already streamed cannot be recalled, which is why
                            // an error after tokens means "discard what was streamed".
                            await FinishAsync(
                                turn, run, ChatTurnOutcome.PermissionLeakBlocked, ChatFallbackText.NotAnswered(language), null,
                                AiChatErrorCodes.AnswerBlocked, [PermissionLeakFlag], CancellationToken.None);
                            settled = true;
                            yield return new AiErrorEvent(AiChatErrorCodes.AnswerBlocked, "The answer was blocked.");
                            yield break;
                        }

                        run.Citations.AddRange(citations.Citations);
                        yield return citations;
                        break;

                    case AiDoneEvent done:
                        {
                            var flags = SafeFlags(done.GuardrailFlags);
                            var outcome = flags.Contains(GuardrailFlagNames.Refused) ? ChatTurnOutcome.Refused
                                : flags.Contains(GuardrailFlagNames.NoRelevantChunks) ? ChatTurnOutcome.NoRelevantChunks
                                : ChatTurnOutcome.Answered;
                            var saved = await FinishAsync(turn, run, outcome, run.Answer.ToString(), done, null, flags, CancellationToken.None);
                            settled = true;
                            if (saved.IsFailure)
                            {
                                yield return new AiErrorEvent(AiChatErrorCodes.InternalError, "The answer could not be saved.");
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
                            yield return new AiErrorEvent(code, Clip(error.Message));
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

    private async Task<bool> AllReadableAsync(IReadOnlyList<AiCitation> citations, HashSet<Guid> readable, CancellationToken cancellationToken)
    {
        var ids = citations.Select(c => c.DocumentId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return true;
        }

        // A document that cannot be found is as unverifiable as one in a hidden folder: fail closed.
        var folders = await documents.GetFolderIdsAsync(ids, cancellationToken);
        return ids.All(id => folders.TryGetValue(id, out var folderId) && readable.Contains(folderId));
    }

    private Task<Result<CompletedChatTurn>> FinishAsync(
        ChatTurn turn,
        Run run,
        ChatTurnOutcome outcome,
        string? answerText,
        AiDoneEvent? done,
        string? errorCode,
        IReadOnlyList<string> flags,
        CancellationToken cancellationToken) =>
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
                flags,
                errorCode),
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

    private static string Clip(string? message) =>
        string.IsNullOrEmpty(message) ? string.Empty : message.Length <= MaxErrorMessageLength ? message : message[..MaxErrorMessageLength];

    /// <summary>Flag names are recorded and sent on, so only plain names get through (the AI service is trusted, not blindly).</summary>
    private static List<string> SafeFlags(IReadOnlyList<string>? flags) =>
        (flags ?? []).Where(flag => flag is not null && SafeName().IsMatch(flag)).Distinct().Take(MaxFlags).ToList();

    private sealed record Step(AiChatEvent? Event, string? FailureCode);

    /// <summary>What a turn has collected so far.</summary>
    private sealed class Run
    {
        public StringBuilder Answer { get; } = new();

        public List<AiCitation> Citations { get; } = [];

        public AiMetaEvent? Meta { get; set; }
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
