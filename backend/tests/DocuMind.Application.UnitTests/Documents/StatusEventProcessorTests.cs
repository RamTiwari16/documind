using System.Text;
using DocuMind.Application.Documents;

namespace DocuMind.Application.UnitTests.Documents;

/// <summary>A5, A11: messages from the worker become results, and a message that cannot be processed is retried, then dead-lettered.</summary>
public class StatusEventProcessorTests
{
    private static readonly Guid DocumentId = Guid.Parse("5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11");
    private static readonly string[] RoleOverride = ["role_override"];

    private readonly IIngestionResultService _results = Substitute.For<IIngestionResultService>();

    private StatusEventProcessor Processor() => new(_results, maxAttempts: 3, retryBase: TimeSpan.FromSeconds(2), retryCap: TimeSpan.FromSeconds(5));

    private static ReadOnlyMemory<byte> Body(string json) => Encoding.UTF8.GetBytes(json);

    private static string Ingested(string id = "5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11", int chunks = 7) =>
        $$"""{"documentId":"{{id}}","chunkCount":{{chunks}},"injectionFlags":["role_override"]}""";

    [Fact]
    public async Task An_ingested_message_applies_the_chunk_count_and_the_flags_and_is_acknowledged()
    {
        _results.ApplyIngestedAsync(DocumentId, 7, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(IngestionApplyResult.Applied);

        var outcome = await Processor().ProcessAsync(IngestionRouting.Ingested, Body(Ingested()), 1, CancellationToken.None);

        outcome.ShouldBe(new StatusOutcome(StatusSettlement.Ack, TimeSpan.Zero));
        await _results.Received(1).ApplyIngestedAsync(
            DocumentId, 7, Arg.Is<IReadOnlyCollection<string>>(flags => flags.SequenceEqual(RoleOverride)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_ingested_message_without_flags_is_fine()
    {
        var body = Body($$"""{"documentId":"{{DocumentId}}","chunkCount":2}""");

        var outcome = await Processor().ProcessAsync(IngestionRouting.Ingested, body, 1, CancellationToken.None);

        outcome.Settlement.ShouldBe(StatusSettlement.Ack);
        await _results.Received(1).ApplyIngestedAsync(DocumentId, 2, Arg.Is<IReadOnlyCollection<string>>(f => f.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_message_applies_the_error_code_and_is_acknowledged()
    {
        var body = Body($$"""{"documentId":"{{DocumentId}}","errorCode":"Pdf.Encrypted","message":"The PDF is password protected."}""");

        var outcome = await Processor().ProcessAsync(IngestionRouting.Failed, body, 1, CancellationToken.None);

        outcome.Settlement.ShouldBe(StatusSettlement.Ack);
        await _results.Received(1).ApplyFailedAsync(DocumentId, "Pdf.Encrypted", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_event_for_a_document_that_is_gone_is_acknowledged_not_retried()
    {
        _results.ApplyIngestedAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(IngestionApplyResult.Ignored);

        var outcome = await Processor().ProcessAsync(IngestionRouting.Ingested, Body(Ingested()), 1, CancellationToken.None);

        outcome.Settlement.ShouldBe(StatusSettlement.Ack);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[1,2]")]
    [InlineData("""{"documentId":"nope","chunkCount":1}""")]
    [InlineData("""{"documentId":"00000000-0000-0000-0000-000000000000","chunkCount":1}""")]
    [InlineData("""{"documentId":"5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11","chunkCount":-1}""")]
    public async Task An_ingested_message_that_cannot_be_read_is_dead_lettered_without_touching_anything(string json)
    {
        var outcome = await Processor().ProcessAsync(IngestionRouting.Ingested, Body(json), 1, CancellationToken.None);

        outcome.Settlement.ShouldBe(StatusSettlement.DeadLetter);
        _results.ReceivedCalls().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"documentId":"5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11"}""")]
    [InlineData("""{"documentId":"5b0a0a52-8f4e-4d0e-9a52-0a3c2f2d9b11","errorCode":""}""")]
    [InlineData("""{"documentId":"00000000-0000-0000-0000-000000000000","errorCode":"Pdf.Encrypted"}""")]
    [InlineData("garbage")]
    public async Task A_failed_message_that_cannot_be_read_is_dead_lettered(string json)
    {
        var outcome = await Processor().ProcessAsync(IngestionRouting.Failed, Body(json), 1, CancellationToken.None);

        outcome.Settlement.ShouldBe(StatusSettlement.DeadLetter);
        _results.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_message_with_an_unexpected_routing_key_is_dead_lettered()
    {
        var outcome = await Processor().ProcessAsync("document.something_else", Body(Ingested()), 1, CancellationToken.None);

        outcome.Settlement.ShouldBe(StatusSettlement.DeadLetter);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    public async Task A_failure_while_applying_is_retried_with_a_growing_delay(int attempt, int seconds)
    {
        _results.ApplyIngestedAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns<IngestionApplyResult>(_ => throw new InvalidOperationException("database is down"));

        var outcome = await Processor().ProcessAsync(IngestionRouting.Ingested, Body(Ingested()), attempt, CancellationToken.None);

        outcome.ShouldBe(new StatusOutcome(StatusSettlement.Retry, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public async Task The_retry_delay_is_capped()
    {
        var processor = new StatusEventProcessor(_results, maxAttempts: 10, retryBase: TimeSpan.FromSeconds(2), retryCap: TimeSpan.FromSeconds(5));
        _results.ApplyFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IngestionApplyResult>(_ => throw new InvalidOperationException("database is down"));
        var body = Body($$"""{"documentId":"{{DocumentId}}","errorCode":"X"}""");

        var outcome = await processor.ProcessAsync(IngestionRouting.Failed, body, 6, CancellationToken.None);

        outcome.ShouldBe(new StatusOutcome(StatusSettlement.Retry, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task The_third_failed_attempt_is_dead_lettered()
    {
        _results.ApplyIngestedAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns<IngestionApplyResult>(_ => throw new InvalidOperationException("database is down"));

        var outcome = await Processor().ProcessAsync(IngestionRouting.Ingested, Body(Ingested()), 3, CancellationToken.None);

        outcome.Settlement.ShouldBe(StatusSettlement.DeadLetter);
    }

    [Fact]
    public async Task A_cancelled_application_is_not_swallowed()
    {
        _results.ApplyIngestedAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns<IngestionApplyResult>(_ => throw new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(
            () => Processor().ProcessAsync(IngestionRouting.Ingested, Body(Ingested()), 1, CancellationToken.None));
    }
}
