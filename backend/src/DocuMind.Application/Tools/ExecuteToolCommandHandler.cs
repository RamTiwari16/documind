using System.Diagnostics;
using System.Text.Json;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Tools;
using DocuMind.Domain.Tools;

namespace DocuMind.Application.Tools;

/// <summary>
/// One tool call (spec 5.2, M6 plan). In this order, and each step ends the call with its own answer:
/// <list type="number">
/// <item>the per-token cap (<c>tool_call_limit</c>): every call counts, the refused ones too, so probing cannot go on for ever;</item>
/// <item>the role table: an unknown tool and a tool outside the caller's CURRENT role (read from the database by the endpoint's
/// authentication, never from the token) give the same <c>tool_not_allowed</c>;</item>
/// <item>the arguments, read strictly and then validated by the tool's own validator (<c>invalid_arguments</c>);</item>
/// <item>the tool itself, behind the guard like every handler, within the time limit (<c>tool_timeout</c>).</item>
/// </list>
/// Every call, whatever happens, leaves ONE audit row written here (so a cut stream or a lying AI service cannot hide a call): the tool, the
/// outcome, the duration and the SHAPE of the arguments (ids and dates kept, a string only as its length), never text. The audit row is the
/// only thing this use case writes; the tools themselves cannot write at all.
/// </summary>
public sealed class ExecuteToolCommandHandler(
    ICurrentUser currentUser,
    IAppDbContext db,
    IAuditTrail audit,
    IToolCallLimiter limiter,
    IToolSettings settings,
    IQueryHandler<ListMyFoldersToolQuery, ListMyFoldersResult> listMyFolders,
    IQueryHandler<SearchFilesToolQuery, SearchFilesResult> searchFiles,
    IQueryHandler<GetDocumentInfoToolQuery, DocumentInfoResult> getDocumentInfo,
    IQueryHandler<SummarizeDocumentToolQuery, SummarizeDocumentResult> summarizeDocument,
    IQueryHandler<GetAuditStatsToolQuery, AuditStatistics> getAuditStats) : ICommandHandler<ExecuteToolCommand, ToolResponse>
{
    /// <summary>The error code of a call whose caller dropped the connection before the answer (recorded in the audit row only).</summary>
    private const string CallerAbortedCode = "caller_aborted";

    /// <summary>How long a cancelled tool is waited for before its failure row is saved anyway.</summary>
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(2);

    private delegate Task<Result<object>> Runner(CancellationToken cancellationToken);

    public async Task<Result<ToolResponse>> Handle(ExecuteToolCommand command, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var userId, out var role))
        {
            return Result.Failure<ToolResponse>(CommonErrors.NotSignedIn);
        }

        var started = Stopwatch.GetTimestamp();
        var known = ToolCatalog.IsKnown(command.ToolName);
        var tool = known ? command.ToolName : ToolCallDetails.UnknownTool; // what the AI service typed is never recorded
        var shape = known ? ToolCallAudit.ShapeOf(tool, command.Arguments) : "{}";

        async Task<Result<ToolResponse>> Refuse(string action, AuditOutcome outcome, string toolOutcome, Error error)
        {
            await RecordAsync(command, userId, action, outcome, tool, toolOutcome, shape, started, error.Code, cancellationToken);
            return Result.Failure<ToolResponse>(error);
        }

        if (!limiter.TryAcquire(command.TokenId, command.TokenExpiresAt))
        {
            return await Refuse(AuditActions.ToolDenied, AuditOutcome.Denied, ToolCallAudit.OutcomeDenied, ToolErrors.CallLimit);
        }

        if (!known || !ToolCatalog.IsAllowed(role, tool))
        {
            return await Refuse(AuditActions.ToolDenied, AuditOutcome.Denied, ToolCallAudit.OutcomeDenied, ToolErrors.NotAllowed);
        }

        var runner = command.BodyIsValid ? Bind(tool, command.Arguments) : null;
        if (runner is null)
        {
            return await Refuse(AuditActions.ToolFailed, AuditOutcome.Failure, ToolCallAudit.OutcomeError, ToolErrors.InvalidArguments);
        }

        Result<object> outcomeOfTool;
        Task<Result<object>>? running = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(settings.ToolTimeout);
            running = runner(limit.Token);
            // WaitAsync: the answer is a 504 at the limit even from a tool that ignores its cancellation token.
            outcomeOfTool = await running.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The abandoned tool may still be unwinding on this scope's database context; saving before it has let go throws "a second
            // operation was started on this context" and the row (and the 504) would be lost (M6 review round 2).
            await SettleAsync(running);
            await TryRecordFailureAsync(command, userId, tool, shape, started, ToolErrors.Timeout.Code);
            return Result.Failure<ToolResponse>(ToolErrors.Timeout);
        }
        catch (OperationCanceledException)
        {
            // The caller went away (the AI service gives up and drops the connection): nobody reads an answer, but the call happened and
            // leaves its row, saved with a token of its own because the caller's is already cancelled. Then the cancellation goes on.
            await SettleAsync(running);
            await TryRecordFailureAsync(command, userId, tool, shape, started, CallerAbortedCode);
            throw;
        }
        catch (Exception)
        {
            // A fault inside a tool is still a call that happened. The audit row says so (no exception text in it), and the exception goes on
            // to the host's handler, which logs it and answers 500.
            await SettleAsync(running);
            await TryRecordFailureAsync(command, userId, tool, shape, started, "tool_error");
            throw;
        }

        if (outcomeOfTool.IsFailure)
        {
            return outcomeOfTool.Error.Type switch
            {
                ErrorType.Forbidden => await Refuse(AuditActions.ToolDenied, AuditOutcome.Denied, ToolCallAudit.OutcomeDenied, ToolErrors.NotAllowed),
                ErrorType.Validation => await Refuse(AuditActions.ToolFailed, AuditOutcome.Failure, ToolCallAudit.OutcomeError, ToolErrors.InvalidArguments),
                _ => await Refuse(AuditActions.ToolFailed, AuditOutcome.Failure, ToolCallAudit.OutcomeError, outcomeOfTool.Error),
            };
        }

        await RecordAsync(command, userId, AuditActions.ToolCalled, AuditOutcome.Success, tool, ToolCallAudit.OutcomeOk, shape, started, null, cancellationToken);
        return new ToolResponse(outcomeOfTool.Value);
    }

    /// <summary>The tool's runner when the arguments are readable, null when they are not. (Their VALUES are checked by the tool's validator.)</summary>
    private Runner? Bind(string tool, JsonElement? arguments)
    {
        switch (tool)
        {
            case ToolNames.ListMyFolders:
                {
                    var reader = new ToolArgumentReader(arguments);
                    return reader.IsValid ? Run(listMyFolders, new ListMyFoldersToolQuery()) : null;
                }

            case ToolNames.SearchFiles:
                {
                    var reader = new ToolArgumentReader(arguments, "nameQuery", "folderId");
                    var query = new SearchFilesToolQuery(reader.Text("nameQuery") ?? string.Empty, reader.Id("folderId"));
                    return reader.IsValid ? Run(searchFiles, query) : null;
                }

            case ToolNames.GetDocumentInfo:
                {
                    var reader = new ToolArgumentReader(arguments, "documentId");
                    var query = new GetDocumentInfoToolQuery(reader.Id("documentId") ?? Guid.Empty);
                    return reader.IsValid ? Run(getDocumentInfo, query) : null;
                }

            case ToolNames.SummarizeDocument:
                {
                    var reader = new ToolArgumentReader(arguments, "documentId");
                    var query = new SummarizeDocumentToolQuery(reader.Id("documentId") ?? Guid.Empty);
                    return reader.IsValid ? Run(summarizeDocument, query) : null;
                }

            case ToolNames.GetAuditStats:
                {
                    var reader = new ToolArgumentReader(arguments, "from", "to");
                    var query = new GetAuditStatsToolQuery(reader.Date("from"), reader.Date("to"));
                    return reader.IsValid ? Run(getAuditStats, query) : null;
                }

            default:
                return null;
        }
    }

    private static Runner Run<TQuery, TResult>(IQueryHandler<TQuery, TResult> handler, TQuery query)
        where TResult : notnull =>
        async cancellationToken =>
        {
            var result = await handler.Handle(query, cancellationToken);
            return result.IsSuccess ? Result.Success<object>(result.Value) : Result.Failure<object>(result.Error);
        };

    private async Task RecordAsync(
        ExecuteToolCommand command,
        Guid userId,
        string action,
        AuditOutcome outcome,
        string tool,
        string toolOutcome,
        string shape,
        long started,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        var milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        audit.Record(new AuditEntry(
            action,
            outcome,
            userId,
            "Chat",
            command.ChatId.ToString(),
            // The tool name is one of the catalog or "unknown"; the error is one of a fixed set of codes: no typed text.
            ToolCallDetails.Format(tool, errorCode),
            new AuditAiDetails(LatencyMs: (int)Math.Min(milliseconds, int.MaxValue), ToolCallsJson: ToolCallAudit.CallJson(tool, toolOutcome, milliseconds, shape))));
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Gives a tool that was cancelled or abandoned a moment to let go of the database context before the audit row is saved on it. Bounded,
    /// so a tool that ignores cancellation cannot hold the answer; its own failure is observed here and never reported (the call already failed).
    /// </summary>
    private static async Task SettleAsync(Task? running)
    {
        if (running is null)
        {
            return;
        }

        using var stopWaiting = new CancellationTokenSource();
        await Task.WhenAny(running, Task.Delay(SettleLimit, stopWaiting.Token));
        await stopWaiting.CancelAsync(); // no timer left running when the tool settled first
        if (running.IsFaulted)
        {
            _ = running.Exception; // observed
        }
    }

    private async Task TryRecordFailureAsync(ExecuteToolCommand command, Guid userId, string tool, string shape, long started, string errorCode)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await RecordAsync(command, userId, AuditActions.ToolFailed, AuditOutcome.Failure, tool, ToolCallAudit.OutcomeError, shape, started, errorCode, limit.Token);
        }
#pragma warning disable CA1031 // The call already failed; failing to audit that must not hide why.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
