using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DocuMind.Application.Chats;
using DocuMind.Infrastructure.Chats;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>
/// The <c>tool</c> event and the tool fields of the request as the HTTP client of the AI service reads and writes them (M6 plan N6).
/// No database and no network: the other side is a scripted message handler. The rules about WHICH names and statuses pass live in the
/// stream processor (<c>ChatStreamProcessorToolTests</c>); here the client only has to read the contract, and refuse what is not it.
/// </summary>
public class HttpAiChatClientToolEventTests
{
    private static readonly string Key = TestSecrets.HexKey();

    private sealed class Handler(string body) : HttpMessageHandler
    {
        public string? Sent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        }
    }

    private static string Frame(string name, string json) => $"event: {name}\ndata: {json}\n\n";

    private static readonly string Meta = Frame("meta", """{"intent":"file_lookup","model":"fake-model","templateVersion":"tools.v1"}""");
    private static readonly string Done = Frame("done", """{"tokensIn":120,"tokensOut":12,"fallbackUsed":false,"guardrailFlags":["tool_used"]}""");

    private static (HttpAiChatClient Client, Handler Handler) Client(string body)
    {
        var handler = new Handler(body);
        var client = new HttpAiChatClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://ai-service.invalid:8000/"), Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(new AiServiceOptions { BaseUrl = "http://ai-service.invalid:8000", InternalApiKey = Key }),
            NullLogger<HttpAiChatClient>.Instance);
        return (client, handler);
    }

    private static AiChatRequest Request(string? token = null, params string[] tools) => new(
        ChatId: Guid.NewGuid(),
        CorrelationId: "corr-1",
        Question: "Which folders can I read?",
        User: new AiChatUser(Guid.NewGuid(), "Asha Rao", "Viewer", "Compliance", "en"),
        AllowedFolderIds: [Guid.NewGuid()],
        Folders: [],
        AllowedTools: tools,
        Memories: [],
        History: new AiChatHistory(null, []),
        ContextToken: token);

    private static async Task<List<AiChatEvent>> ReadAsync(HttpAiChatClient client, AiChatRequest? request = null)
    {
        var events = new List<AiChatEvent>();
        await foreach (var chatEvent in client.StreamAsync(request ?? Request(), CancellationToken.None))
        {
            events.Add(chatEvent);
        }

        return events;
    }

    [Fact]
    public async Task A_tool_event_is_read_with_its_name_and_status_in_order()
    {
        var (client, _) = Client(Meta
            + Frame("tool", """{"name":"search_files","status":"running"}""")
            + Frame("tool", """{"name":"search_files","status":"ok"}""")
            + Done);

        var events = await ReadAsync(client);

        events.OfType<AiToolEvent>().Select(e => (e.Name, e.Status)).ShouldBe([("search_files", "running"), ("search_files", "ok")]);
        events.Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiToolEvent", "AiToolEvent", "AiDoneEvent"]);
    }

    [Fact]
    public async Task Tool_events_before_the_meta_event_are_read_and_a_stream_with_no_tool_event_is_read_too()
    {
        var (before, _) = Client(Frame("tool", """{"name":"search_files","status":"running"}""") + Frame("tool", """{"name":"search_files","status":"ok"}""") + Meta + Done);
        var (none, _) = Client(Meta + Done);

        (await ReadAsync(before)).Select(e => e.GetType().Name).ShouldBe(["AiToolEvent", "AiToolEvent", "AiMetaEvent", "AiDoneEvent"]);
        (await ReadAsync(none)).Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiDoneEvent"]);
    }

    [Fact]
    public async Task The_event_name_on_the_wire_is_tool()
    {
        AiChatEventNames.Tool.ShouldBe("tool");
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData("""{"status":"ok"}""")]
    [InlineData("""{"name":"search_files"}""")]
    [InlineData("""{"name":null,"status":"ok"}""")]
    [InlineData("""{"name":"search_files","status":null}""")]
    [InlineData("""{"name":5,"status":"ok"}""")]
    [InlineData("not json")]
    public async Task A_tool_event_that_is_not_the_contract_is_a_protocol_failure(string data)
    {
        var (client, _) = Client(Meta + Frame("tool", data) + Done);

        await Should.ThrowAsync<AiChatProtocolException>(() => ReadAsync(client));
    }

    [Fact]
    public async Task A_tool_event_carrying_extra_fields_is_still_read_as_name_and_status_only()
    {
        var (client, _) = Client(Meta + Frame("tool", """{"name":"search_files","status":"ok","secret":"x","arguments":{"a":1}}""") + Done);

        var tool = (await ReadAsync(client)).OfType<AiToolEvent>().Single();

        tool.ShouldBe(new AiToolEvent("search_files", "ok"));
    }

    [Fact]
    public async Task The_request_carries_the_allowed_tools_and_the_context_token_in_the_body()
    {
        var (client, handler) = Client(Meta + Done);

        await ReadAsync(client, Request("ctx.token.value", "list_my_folders", "search_files"));

        var body = JsonDocument.Parse(handler.Sent!).RootElement;
        body.GetProperty("allowedTools").EnumerateArray().Select(t => t.GetString()).ShouldBe(["list_my_folders", "search_files"]);
        body.GetProperty("contextToken").GetString().ShouldBe("ctx.token.value");
    }

    [Fact]
    public async Task An_event_the_client_does_not_know_is_still_skipped_so_the_contract_can_grow()
    {
        var (client, _) = Client(Meta + Frame("something_new", """{"a":1}""") + Done);

        (await ReadAsync(client)).Select(e => e.GetType().Name).ShouldBe(["AiMetaEvent", "AiDoneEvent"]);
    }
}
