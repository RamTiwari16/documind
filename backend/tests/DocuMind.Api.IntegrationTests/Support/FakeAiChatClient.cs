using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DocuMind.Application.Chats;

namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>
/// The AI service, scripted. A test sets <see cref="Script"/> to say what the "service" sends for the next calls and reads
/// <see cref="Requests"/> to see exactly what the API sent it. Registered in every test host in place of the real HTTP client, so no
/// test needs an AI service (and none can reach one).
/// </summary>
public sealed class FakeAiChatClient : IAiChatClient
{
    private readonly ConcurrentQueue<AiChatRequest> _requests = new();

    /// <summary>What the API sent, oldest first.</summary>
    public IReadOnlyList<AiChatRequest> Requests => [.. _requests];

    /// <summary>What the "service" does for a call. The default is a short, valid answer without citations.</summary>
    public Func<AiChatRequest, CancellationToken, IAsyncEnumerable<AiChatEvent>> Script { get; set; } = DefaultScript;

    public static readonly Func<AiChatRequest, CancellationToken, IAsyncEnumerable<AiChatEvent>> DefaultScript =
        (_, _) => Events(Meta(), new AiTokenEvent("Hello "), new AiTokenEvent("world."), Done());

    public IAsyncEnumerable<AiChatEvent> StreamAsync(AiChatRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return Script(request, cancellationToken);
    }

    public void Reset()
    {
        _requests.Clear();
        Script = DefaultScript;
    }

    public static AiMetaEvent Meta(string model = "fake-model") => new("document_question", model, "system.v1");

    public static AiDoneEvent Done(int tokensIn = 120, int tokensOut = 12, bool fallbackUsed = false, params string[] flags) =>
        new() { TokensIn = tokensIn, TokensOut = tokensOut, FallbackUsed = fallbackUsed, GuardrailFlags = flags };

    public static async IAsyncEnumerable<AiChatEvent> Events(params AiChatEvent[] events)
    {
        foreach (var chatEvent in events)
        {
            yield return chatEvent;
        }

        await Task.CompletedTask;
    }

    /// <summary>Sends the events, then fails the way a cut connection does.</summary>
    public static async IAsyncEnumerable<AiChatEvent> EventsThenCut(params AiChatEvent[] events)
    {
        foreach (var chatEvent in events)
        {
            yield return chatEvent;
        }

        await Task.CompletedTask;
        throw new AiChatUnavailableException("The connection to the AI service was lost.");
    }

    /// <summary>Fails before the first event, like a service that is down.</summary>
    public static async IAsyncEnumerable<AiChatEvent> Down()
    {
        await Task.CompletedTask;
        throw new AiChatUnavailableException("The AI service could not be reached.");
#pragma warning disable CS0162 // unreachable: an iterator needs a yield to be an iterator
        yield break;
#pragma warning restore CS0162
    }

    /// <summary>
    /// Sends the events, tells the test they are out (<paramref name="sent"/>), then waits until the test lets go
    /// (<paramref name="release"/>) or the caller cancels (which ends the wait with the caller's cancellation, like a real read).
    /// </summary>
    public static async IAsyncEnumerable<AiChatEvent> EventsThenWait(
        TaskCompletionSource sent, Task release, AiChatEvent[] first, AiChatEvent[] last, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chatEvent in first)
        {
            yield return chatEvent;
        }

        sent.TrySetResult();
        await release.WaitAsync(cancellationToken);

        foreach (var chatEvent in last)
        {
            yield return chatEvent;
        }
    }
}
