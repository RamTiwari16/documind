using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Infrastructure.Chats;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// The HTTP client of the AI service (ADR-010): the request it sends, the server-sent events it reads (also when they arrive in
/// pieces), and every way the other side can fail. No database and no network: the other side is a scripted message handler.
/// </summary>
public class HttpAiChatClientTests
{
    private static readonly string Key = TestSecrets.HexKey();

    private static AiChatRequest Request(string correlationId = "corr-123") => new(
        ChatId: Guid.NewGuid(),
        CorrelationId: correlationId,
        Question: "What is the notice period?",
        User: new AiChatUser(Guid.NewGuid(), "Asha Rao", "Viewer", "Compliance", "en"),
        AllowedFolderIds: [Guid.NewGuid()],
        Folders: [],
        AllowedTools: [],
        Memories: [],
        History: new AiChatHistory(null, [new AiChatHistoryMessage("user", "earlier question")]),
        ContextToken: null);

    private static string Frame(string name, string json) => $"event: {name}\ndata: {json}\n\n";

    private static readonly string Meta = Frame("meta", """{"intent":"document_question","model":"fake-model","templateVersion":"system.v1"}""");
    private static readonly string Token = Frame("token", """{"text":"Three months "}""");
    private static readonly string Done = Frame("done", """{"tokensIn":120,"tokensOut":12,"fallbackUsed":false,"guardrailFlags":["no_relevant_chunks"]}""");

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public string? Method { get; private set; }

        public Uri? Uri { get; private set; }

        public HttpRequestHeaders? Headers { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method.Method;
            Uri = request.RequestUri;
            Headers = request.Headers;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return await respond(request, cancellationToken);
        }
    }

    /// <summary>A body that arrives in the given pieces, then does <paramref name="atEnd"/> (nothing means: the stream ends).</summary>
    private sealed class PiecesStream(IEnumerable<byte[]> pieces, Func<CancellationToken, Task>? atEnd = null, TimeSpan? delayBeforeEachPiece = null) : Stream
    {
        private readonly Queue<byte[]> _pieces = new(pieces);
        private byte[] _current = [];
        private int _offset;

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _current.Length)
            {
                if (_pieces.Count == 0)
                {
                    if (atEnd is not null)
                    {
                        await atEnd(cancellationToken);
                    }

                    return 0;
                }

                if (delayBeforeEachPiece is { } delay)
                {
                    await Task.Delay(delay, cancellationToken);
                }

                _current = _pieces.Dequeue();
                _offset = 0;
            }

            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static byte[][] Whole(params string[] frames) => [Encoding.UTF8.GetBytes(string.Concat(frames))];

    private static byte[][] OneByteAtATime(string text) => Encoding.UTF8.GetBytes(text).Select(b => new[] { b }).ToArray();

    private static HttpResponseMessage Stream(Stream body, string contentType = "text/event-stream", HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status) { Content = new StreamContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return response;
    }

    private static HttpAiChatClient Client(FakeHandler handler, TimeSpan? idle = null, Action<AiServiceOptions>? configure = null)
    {
        var settings = new AiServiceOptions
        {
            BaseUrl = "http://ai-service.invalid:8000",
            InternalApiKey = Key,
            StreamIdleTimeout = idle ?? TimeSpan.FromSeconds(30),
        };
        configure?.Invoke(settings);
        return new HttpAiChatClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://ai-service.invalid:8000/"), Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(settings),
            NullLogger<HttpAiChatClient>.Instance);
    }

    private static async Task<List<AiChatEvent>> ReadAllAsync(HttpAiChatClient client, CancellationToken cancellationToken = default)
    {
        var events = new List<AiChatEvent>();
        await foreach (var chatEvent in client.StreamAsync(Request(), cancellationToken))
        {
            events.Add(chatEvent);
        }

        return events;
    }

    private static FakeHandler Serving(params byte[][] pieces) => new((_, _) => Task.FromResult(Stream(new PiecesStream(pieces))));

    // --- the request ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task It_posts_the_contract_body_to_v1_chat_with_the_internal_key_and_the_correlation_id()
    {
        var handler = Serving(Whole(Meta, Done));
        var request = Request("corr-xyz");

        await foreach (var _ in Client(handler).StreamAsync(request, CancellationToken.None))
        {
        }

        handler.Method.ShouldBe("POST");
        handler.Uri!.ToString().ShouldBe("http://ai-service.invalid:8000/v1/chat");
        handler.Headers!.GetValues("X-Internal-Api-Key").ShouldBe([Key]);
        handler.Headers.GetValues("X-Correlation-Id").ShouldBe(["corr-xyz"]);
        handler.Headers.Accept.Select(a => a.MediaType).ShouldBe(["text/event-stream"]);
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        body.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["chatId", "correlationId", "question", "user", "allowedFolderIds", "folders", "allowedTools", "memories", "history", "contextToken"],
            ignoreOrder: true);
        body.GetProperty("question").GetString().ShouldBe("What is the notice period?");
        body.GetProperty("user").GetProperty("role").GetString().ShouldBe("Viewer");
        body.GetProperty("allowedFolderIds")[0].GetGuid().ShouldBe(request.AllowedFolderIds[0]);
        body.GetProperty("history").GetProperty("messages")[0].GetProperty("role").GetString().ShouldBe("user");
        body.GetProperty("history").GetProperty("summary").ValueKind.ShouldBe(JsonValueKind.Null);
        body.GetProperty("contextToken").ValueKind.ShouldBe(JsonValueKind.Null);
        handler.Body!.ShouldNotContain(Key); // the key goes in a header, never in the body
    }

    [Fact]
    public async Task It_sends_the_folders_the_memories_the_summary_and_the_unsummarised_messages_as_the_contract_says()
    {
        var folderId = Guid.NewGuid();
        var memoryId = Guid.NewGuid();
        var request = Request() with
        {
            AllowedFolderIds = [folderId],
            Folders = [new AiChatFolder(folderId, "Public Circulars")],
            Memories = [new AiChatMemory(memoryId, "Prefers short answers")],
            History = new AiChatHistory(
                "The user asked about leave.",
                [new AiChatHistoryMessage("user", "q"), new AiChatHistoryMessage("assistant", "a")]),
        };
        var handler = Serving(Whole(Meta, Done));

        await foreach (var _ in Client(handler).StreamAsync(request, CancellationToken.None))
        {
        }

        var body = JsonDocument.Parse(handler.Body!).RootElement;
        body.GetProperty("folders").GetArrayLength().ShouldBe(1);
        body.GetProperty("folders")[0].GetProperty("id").GetGuid().ShouldBe(folderId);
        body.GetProperty("folders")[0].GetProperty("name").GetString().ShouldBe("Public Circulars");
        body.GetProperty("memories")[0].GetProperty("id").GetGuid().ShouldBe(memoryId);
        body.GetProperty("memories")[0].GetProperty("text").GetString().ShouldBe("Prefers short answers");
        body.GetProperty("history").GetProperty("summary").GetString().ShouldBe("The user asked about leave.");
        body.GetProperty("history").GetProperty("messages").GetArrayLength().ShouldBe(2);
        body.GetProperty("allowedFolderIds")[0].GetGuid().ShouldBe(folderId);
    }

    [Fact]
    public async Task The_request_body_has_no_email_token_or_key_even_with_memories_and_a_summary()
    {
        var request = Request() with
        {
            Memories = [new AiChatMemory(Guid.NewGuid(), "Prefers short answers")],
            History = new AiChatHistory("A summary.", [new AiChatHistoryMessage("user", "q")]),
        };
        var handler = Serving(Whole(Meta, Done));

        await foreach (var _ in Client(handler).StreamAsync(request, CancellationToken.None))
        {
        }

        handler.Body!.ShouldNotContain("@");
        handler.Body!.ShouldNotContain(Key);
        handler.Body!.ShouldNotContain("Bearer");
    }

    // --- reading events --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task It_reads_every_event_of_the_contract()
    {
        var documentId = Guid.NewGuid();
        var citations = Frame("citations", $$"""{"citations":[{"n":1,"documentId":"{{documentId}}","fileName":"Leave policy.pdf","page":3}]}""");
        var error = Frame("error", """{"code":"llm_unavailable","message":"Both models are down."}""");

        var events = await ReadAllAsync(Client(Serving(Whole(Meta, Token, citations, Done, error))));

        events.Count.ShouldBe(5);
        events[0].ShouldBe(new AiMetaEvent("document_question", "fake-model", "system.v1"));
        events[1].ShouldBe(new AiTokenEvent("Three months "));
        events[2].ShouldBeOfType<AiCitationsEvent>().Citations.ShouldBe([new AiCitation(1, documentId, "Leave policy.pdf", 3)]);
        var done = events[3].ShouldBeOfType<AiDoneEvent>();
        done.TokensIn.ShouldBe(120);
        done.TokensOut.ShouldBe(12);
        done.FallbackUsed.ShouldBeFalse();
        done.GuardrailFlags.ShouldBe(["no_relevant_chunks"]);
        done.MessageId.ShouldBeNull();
        events[4].ShouldBe(new AiErrorEvent("llm_unavailable", "Both models are down."));
    }

    [Fact]
    public async Task Events_are_read_correctly_when_they_arrive_one_byte_at_a_time()
    {
        var events = await ReadAllAsync(Client(Serving(OneByteAtATime(Meta + Token + Done))));

        events.Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiTokenEvent", "AiDoneEvent"]);
    }

    [Fact]
    public async Task A_multi_byte_character_split_between_two_pieces_is_read_whole()
    {
        var text = Frame("token", """{"text":"नमस्ते 😀 done"}""");
        var bytes = Encoding.UTF8.GetBytes(text);
        var cut = Array.IndexOf(bytes, (byte)0xF0) + 2; // in the middle of the emoji

        var events = await ReadAllAsync(Client(Serving([.. new[] { bytes[..cut], bytes[cut..], Encoding.UTF8.GetBytes(Done) }])));

        events[0].ShouldBe(new AiTokenEvent("नमस्ते 😀 done"));
    }

    [Fact]
    public async Task Events_with_carriage_return_line_ends_are_read_too()
    {
        var crlf = (Meta + Token + Done).Replace("\n", "\r\n", StringComparison.Ordinal);

        var events = await ReadAllAsync(Client(Serving(Whole(crlf))));

        events.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Comments_and_events_this_version_does_not_know_are_skipped()
    {
        var events = await ReadAllAsync(Client(Serving(Whole(": keep-alive\n\n", Meta, Frame("tool", """{"name":"x","status":"started"}"""), Token, "event: surprise\ndata: not json\n\n", Done))));

        events.Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiTokenEvent", "AiDoneEvent"]);
    }

    [Fact]
    public async Task A_done_event_without_guardrail_flags_means_no_flags()
    {
        var events = await ReadAllAsync(Client(Serving(Whole(Frame("done", """{"tokensIn":1,"tokensOut":2,"fallbackUsed":true}""")))));

        events.ShouldHaveSingleItem().ShouldBeOfType<AiDoneEvent>().GuardrailFlags.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_first_event_is_available_before_the_response_has_ended_the_call_does_not_wait_for_the_whole_answer()
    {
        var release = new TaskCompletionSource();
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(new PiecesStream(Whole(Meta), atEnd: _ => release.Task))));
        await using var events = Client(handler).StreamAsync(Request(), CancellationToken.None).GetAsyncEnumerator();

        (await events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue(); // would hang if the body were buffered

        events.Current.ShouldBeOfType<AiMetaEvent>();
        release.SetResult();
    }

    [Fact]
    public async Task Stopping_early_closes_the_response_so_the_upstream_call_is_cancelled()
    {
        var body = new PiecesStream(Whole(Meta, Token, Done));
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(body)));
        await using (var events = Client(handler).StreamAsync(Request(), CancellationToken.None).GetAsyncEnumerator())
        {
            await events.MoveNextAsync();
        }

        body.Disposed.ShouldBeTrue();
    }

    // --- the memory and summary events (M5: parsed here, never forwarded to the client) ----------------------------------------------

    private static string MemoryFrame(string text) => Frame("memory", $$"""{"text":"{{text}}"}""");

    private static string SummaryFrame(string text, int covers) => Frame("summary", $$"""{"text":"{{text}}","coversMessages":{{covers}}}""");

    [Fact]
    public void The_wire_names_of_the_new_events_are_memory_and_summary()
    {
        AiChatEventNames.Memory.ShouldBe("memory");
        AiChatEventNames.Summary.ShouldBe("summary");
    }

    [Fact]
    public async Task It_reads_the_memory_and_summary_events_in_order_with_the_other_events()
    {
        var events = await ReadAllAsync(Client(Serving(Whole(Meta, Token, MemoryFrame("Prefers short answers"), SummaryFrame("The user asked about leave.", 4), Done))));

        events.Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiTokenEvent", "AiMemoryEvent", "AiSummaryEvent", "AiDoneEvent"]);
        events[2].ShouldBe(new AiMemoryEvent("Prefers short answers"));
        events[3].ShouldBe(new AiSummaryEvent("The user asked about leave.", 4));
    }

    [Fact]
    public async Task A_memory_in_Hindi_arriving_one_byte_at_a_time_is_read_whole()
    {
        var frame = MemoryFrame("हमेशा छोटे उत्तर दें");

        var events = await ReadAllAsync(Client(Serving(OneByteAtATime(Meta + frame + Done))));

        events[1].ShouldBe(new AiMemoryEvent("हमेशा छोटे उत्तर दें"));
    }

    [Fact]
    public async Task A_memory_of_exactly_500_characters_is_accepted()
    {
        var text = new string('m', 500);

        var events = await ReadAllAsync(Client(Serving(Whole(Meta, MemoryFrame(text), Done))));

        events.OfType<AiMemoryEvent>().Single().Text.ShouldBe(text);
    }

    [Fact]
    public async Task A_memory_of_501_characters_is_dropped_and_the_turn_still_completes()
    {
        // Plan N4: an over-long memory/summary is IGNORED. It arrives after the answer was streamed, so raising here would turn a good
        // answer into an error; the event is simply not passed on.
        var text = new string('m', 501);

        var events = await ReadAllAsync(Client(Serving(Whole(Meta, Token, MemoryFrame(text), Done))));

        events.Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiTokenEvent", "AiDoneEvent"]);
    }

    [Fact]
    public async Task A_memory_longer_than_500_UTF16_units_in_Hindi_is_dropped_too()
    {
        var text = string.Concat(Enumerable.Repeat("छोटे ", 101)); // 505 UTF-16 units

        var events = await ReadAllAsync(Client(Serving(Whole(Meta, MemoryFrame(text), Done))));

        events.OfType<AiMemoryEvent>().ShouldBeEmpty();
        events.OfType<AiDoneEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_summary_of_exactly_4000_characters_is_accepted()
    {
        var text = new string('s', 4000);

        var events = await ReadAllAsync(Client(Serving(Whole(Meta, SummaryFrame(text, 4), Done))));

        events.OfType<AiSummaryEvent>().Single().Text.ShouldBe(text);
    }

    [Fact]
    public async Task A_summary_of_4001_characters_is_dropped_and_the_turn_still_completes()
    {
        // Plan N4: "a summary over 4,000 chars is ignored" (see the memory case above for why it is not a failure).
        var text = new string('s', 4001);

        var events = await ReadAllAsync(Client(Serving(Whole(Meta, Token, SummaryFrame(text, 4), Done))));

        events.Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiTokenEvent", "AiDoneEvent"]);
    }

    [Theory]
    [InlineData("memory", """{"nothing":"here"}""")]
    [InlineData("memory", """{"text":null}""")]
    [InlineData("memory", "this is not json")]
    [InlineData("summary", """{"text":"x"}""")]
    [InlineData("summary", """{"coversMessages":3}""")]
    [InlineData("summary", """{"text":"x","coversMessages":-1}""")]
    [InlineData("summary", """{"text":null,"coversMessages":3}""")]
    [InlineData("summary", "this is not json")]
    public async Task A_memory_or_summary_event_that_does_not_match_the_contract_is_a_protocol_failure_that_does_not_echo_the_data(string name, string data)
    {
        var handler = Serving(Whole(Meta, Frame(name, data)));

        var failure = await Should.ThrowAsync<AiChatProtocolException>(() => ReadAllAsync(Client(handler)));

        failure.Message.ShouldNotContain(data);
    }

    // --- failures before the first event --------------------------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task An_error_status_is_an_unavailable_failure_on_the_first_read(HttpStatusCode status)
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent($"secret detail {Key}") }));
        var stream = Client(handler).StreamAsync(Request(), CancellationToken.None); // nothing is sent until the first read

        var failure = await Should.ThrowAsync<AiChatUnavailableException>(async () => await stream.GetAsyncEnumerator().MoveNextAsync());

        failure.IsTimeout.ShouldBeFalse();
        failure.Message.ShouldContain(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
        failure.Message.ShouldNotContain(Key);
        failure.Message.ShouldNotContain("secret detail"); // the body of an error is never kept
    }

    [Fact]
    public async Task Nothing_is_sent_until_the_first_event_is_asked_for()
    {
        var handler = Serving(Whole(Meta, Done));

        _ = Client(handler).StreamAsync(Request(), CancellationToken.None).GetAsyncEnumerator();
        await Task.Delay(50);

        handler.Method.ShouldBeNull();
    }

    [Fact]
    public async Task A_connection_that_fails_is_an_unavailable_failure()
    {
        var handler = new FakeHandler((_, _) => throw new HttpRequestException($"Connection refused to {Key}"));

        var failure = await Should.ThrowAsync<AiChatUnavailableException>(() => ReadAllAsync(Client(handler)));

        failure.Message.ShouldNotContain(Key);
        failure.IsTimeout.ShouldBeFalse();
    }

    [Fact]
    public async Task A_success_response_that_is_not_an_event_stream_is_an_unavailable_failure()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(new PiecesStream(Whole("<html>a proxy error page</html>")), "text/html")));

        await Should.ThrowAsync<AiChatUnavailableException>(() => ReadAllAsync(Client(handler)));
    }

    [Fact]
    public async Task A_server_that_never_answers_is_a_timeout_failure_after_the_idle_time()
    {
        var handler = new FakeHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        });

        var failure = await Should.ThrowAsync<AiChatUnavailableException>(() => ReadAllAsync(Client(handler, TimeSpan.FromMilliseconds(250))).WaitAsync(TimeSpan.FromSeconds(10)));

        failure.IsTimeout.ShouldBeTrue();
    }

    // --- failures in the middle ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_stream_cut_in_the_middle_is_an_unavailable_failure_after_the_events_that_did_arrive()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(new PiecesStream(Whole(Meta, Token), atEnd: _ => throw new IOException("The response ended prematurely.")))));
        var received = new List<AiChatEvent>();

        await Should.ThrowAsync<AiChatUnavailableException>(async () =>
        {
            await foreach (var chatEvent in Client(handler).StreamAsync(Request(), CancellationToken.None))
            {
                received.Add(chatEvent);
            }
        });

        received.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Silence_between_events_for_longer_than_the_idle_time_is_a_timeout_failure()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(new PiecesStream(Whole(Meta), atEnd: token => Task.Delay(Timeout.Infinite, token)))));
        var received = new List<AiChatEvent>();

        var failure = await Should.ThrowAsync<AiChatUnavailableException>(async () =>
        {
            await foreach (var chatEvent in Client(handler, TimeSpan.FromMilliseconds(300)).StreamAsync(Request(), CancellationToken.None))
            {
                received.Add(chatEvent);
            }
        }).WaitAsync(TimeSpan.FromSeconds(10));

        failure.IsTimeout.ShouldBeTrue();
        received.Count.ShouldBe(1); // the first event was delivered at once
    }

    [Fact]
    public async Task A_slow_answer_is_not_cut_off_while_events_keep_arriving()
    {
        // Each gap (150 ms) is shorter than the idle time (400 ms), the whole answer (750 ms) is longer: only SILENCE is bounded.
        var pieces = new[] { Meta, Token, Token, Token, Done }.Select(piece => Encoding.UTF8.GetBytes(piece));
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(new PiecesStream(pieces, delayBeforeEachPiece: TimeSpan.FromMilliseconds(150)))));
        var client = Client(handler, TimeSpan.FromMilliseconds(400));

        var events = await ReadAllAsync(client);

        events.Count.ShouldBe(5);
    }

    [Theory]
    [InlineData("token", """{"nothing":"here"}""")]
    [InlineData("token", """{"text":null}""")]
    [InlineData("token", "this is not json")]
    [InlineData("meta", """{"intent":"document_question","templateVersion":"system.v1"}""")]
    [InlineData("citations", """{"citations":[{"n":1,"documentId":"not-a-guid","fileName":"a.pdf","page":1}]}""")]
    [InlineData("citations", """{"citations":[{"n":1,"documentId":"3f2c0c3a-0000-4000-8000-000000000001","page":1}]}""")]
    [InlineData("citations", """{"citations":[{"n":0,"documentId":"3f2c0c3a-0000-4000-8000-000000000001","fileName":"a.pdf","page":1}]}""")]
    [InlineData("citations", """{"citations":null}""")]
    [InlineData("done", """{"tokensOut":12,"fallbackUsed":false}""")]
    [InlineData("done", """{"tokensIn":1,"tokensOut":2,"fallbackUsed":false,"guardrailFlags":null}""")]
    [InlineData("error", """{"code":"x"}""")]
    public async Task An_event_that_does_not_match_the_contract_is_a_protocol_failure_that_does_not_echo_the_data(string name, string data)
    {
        var handler = Serving(Whole(Meta, Frame(name, data)));

        var failure = await Should.ThrowAsync<AiChatProtocolException>(() => ReadAllAsync(Client(handler)));

        failure.Message.ShouldNotContain(data); // the data may hold text from an answer
    }

    [Fact]
    public async Task Cancelling_ends_the_read_with_a_cancellation_not_an_unavailable_failure()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(new PiecesStream(Whole(Meta), atEnd: token => Task.Delay(Timeout.Infinite, token)))));
        var received = new List<AiChatEvent>();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chatEvent in Client(handler).StreamAsync(Request(), cancel.Token))
            {
                received.Add(chatEvent);
                await cancel.CancelAsync();
            }
        }).WaitAsync(TimeSpan.FromSeconds(10));

        received.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Cancelling_before_the_response_arrives_is_a_cancellation_too()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new FakeHandler(async (_, token) =>
        {
            await cancel.CancelAsync();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage();
        });

        await Should.ThrowAsync<OperationCanceledException>(() => ReadAllAsync(Client(handler), cancel.Token));
    }

    // --- volume limits: a service that does not stop -------------------------------------------------------------------------

    /// <summary>A body that starts with the given text and then never ends: it serves 'a' for ever, and counts what it served.</summary>
    private sealed class EndlessStream(string prefix) : Stream
    {
        private readonly byte[] _prefix = Encoding.UTF8.GetBytes(prefix);
        private int _prefixSent;

        public long BytesServed { get; private set; }

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Math.Min(buffer.Length, 4096);
            var fromPrefix = Math.Min(count, _prefix.Length - _prefixSent);
            _prefix.AsMemory(_prefixSent, fromPrefix).CopyTo(buffer);
            _prefixSent += fromPrefix;
            buffer.Span[fromPrefix..count].Fill((byte)'a');
            BytesServed += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task One_endless_line_without_a_line_break_is_cut_at_the_byte_limit_and_the_response_is_closed()
    {
        var body = new EndlessStream("event: token\ndata: {\"text\":\"");
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(body)));
        var client = Client(handler, configure: options => options.MaxStreamBytes = 64 * 1024);

        var failure = await Should.ThrowAsync<AiChatProtocolException>(() => ReadAllAsync(client)).WaitAsync(TimeSpan.FromSeconds(20));

        failure.Message.ShouldContain("65536");
        body.BytesServed.ShouldBeLessThan(4 * 64 * 1024); // memory stayed bounded: nowhere near the 300 MB a client could be fed
        body.Disposed.ShouldBeTrue(); // the upstream call is closed
    }

    [Fact]
    public async Task A_stream_within_the_byte_limit_is_read_in_full()
    {
        var events = await ReadAllAsync(Client(Serving(Whole(Meta, Token, Done)), configure: options => options.MaxStreamBytes = 1024));

        events.Count.ShouldBe(3);
    }

    [Fact]
    public async Task More_empty_token_events_than_the_limit_are_a_protocol_failure_and_stop_at_the_limit()
    {
        var empty = Frame("token", """{"text":""}""");
        var body = new PiecesStream(Whole(Meta, string.Concat(Enumerable.Repeat(empty, 500))));
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(body)));
        var received = new List<AiChatEvent>();

        await Should.ThrowAsync<AiChatProtocolException>(async () =>
        {
            await foreach (var chatEvent in Client(handler, configure: options => options.MaxEvents = 100).StreamAsync(Request(), CancellationToken.None))
            {
                received.Add(chatEvent);
            }
        });

        received.Count.ShouldBe(100); // the 101st event is the one that was refused
        body.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Events_that_are_skipped_count_towards_the_limit_too()
    {
        var unknown = "event: surprise\ndata: 1\n\n";
        var handler = Serving(Whole(string.Concat(Enumerable.Repeat(unknown, 50))));

        await Should.ThrowAsync<AiChatProtocolException>(() => ReadAllAsync(Client(handler, configure: options => options.MaxEvents = 10)));
    }

    [Fact]
    public async Task A_stream_that_never_pauses_still_ends_at_the_turn_deadline_as_a_protocol_failure()
    {
        // An event every 100 ms keeps the idle timer (400 ms) quiet for ever; only the deadline (800 ms) can end it.
        var pieces = Enumerable.Range(0, 200).Select(_ => Encoding.UTF8.GetBytes(Token)).Prepend(Encoding.UTF8.GetBytes(Meta));
        var body = new PiecesStream(pieces, delayBeforeEachPiece: TimeSpan.FromMilliseconds(100));
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(body)));
        var client = Client(handler, TimeSpan.FromMilliseconds(400), options => options.MaxTurnDuration = TimeSpan.FromMilliseconds(800));
        var started = System.Diagnostics.Stopwatch.StartNew();

        var failure = await Should.ThrowAsync<AiChatProtocolException>(() => ReadAllAsync(client)).WaitAsync(TimeSpan.FromSeconds(15));

        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10)); // not the 20 seconds the stream would have taken
        failure.Message.ShouldContain("longer");
        body.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Silence_is_still_an_unavailable_timeout_not_a_protocol_failure_when_the_deadline_is_far_away()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Stream(new PiecesStream(Whole(Meta), atEnd: token => Task.Delay(Timeout.Infinite, token)))));
        var client = Client(handler, TimeSpan.FromMilliseconds(300), options => options.MaxTurnDuration = TimeSpan.FromMinutes(5));

        var failure = await Should.ThrowAsync<AiChatUnavailableException>(() => ReadAllAsync(client)).WaitAsync(TimeSpan.FromSeconds(10));

        failure.IsTimeout.ShouldBeTrue();
    }

    [Fact]
    public async Task A_citation_with_a_file_name_longer_than_260_characters_is_a_protocol_failure()
    {
        var name = new string('n', 261);
        var citations = Frame("citations", $$"""{"citations":[{"n":1,"documentId":"3f2c0c3a-0000-4000-8000-000000000001","fileName":"{{name}}","page":1}]}""");

        var failure = await Should.ThrowAsync<AiChatProtocolException>(() => ReadAllAsync(Client(Serving(Whole(Meta, citations)))));

        failure.Message.ShouldNotContain(name);
    }

    [Fact]
    public async Task A_citation_with_an_empty_file_name_is_a_protocol_failure()
    {
        var citations = Frame("citations", """{"citations":[{"n":1,"documentId":"3f2c0c3a-0000-4000-8000-000000000001","fileName":"","page":1}]}""");

        await Should.ThrowAsync<AiChatProtocolException>(() => ReadAllAsync(Client(Serving(Whole(Meta, citations)))));
    }

    [Fact]
    public async Task A_citation_with_a_file_name_of_exactly_260_characters_is_accepted()
    {
        var name = new string('n', 260);
        var citations = Frame("citations", $$"""{"citations":[{"n":1,"documentId":"3f2c0c3a-0000-4000-8000-000000000001","fileName":"{{name}}","page":1}]}""");

        var events = await ReadAllAsync(Client(Serving(Whole(Meta, citations, Done))));

        events.OfType<AiCitationsEvent>().Single().Citations.Single().FileName.ShouldBe(name);
    }
}
