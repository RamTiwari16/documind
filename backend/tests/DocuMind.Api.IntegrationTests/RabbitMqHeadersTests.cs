using System.Text;
using DocuMind.Infrastructure.Messaging;

namespace DocuMind.Api.IntegrationTests;

/// <summary>A11: headers are input from outside. Wrong types or absurd values never become a crash or a wrong attempt count.</summary>
public class RabbitMqHeadersTests
{
    private static Dictionary<string, object?> With(string name, object? value) => new() { [name] = value };

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(1, 1)]
    public void The_attempt_is_read_from_our_own_header_in_any_integer_width(int value, int expected)
    {
        RabbitMqHeaders.Attempt(With("x-attempt", value)).ShouldBe(expected);
        RabbitMqHeaders.Attempt(With("x-attempt", (long)value)).ShouldBe(expected);
        RabbitMqHeaders.Attempt(With("x-attempt", (short)value)).ShouldBe(expected);
        RabbitMqHeaders.Attempt(With("x-attempt", (byte)value)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2")]
    [InlineData(0)]
    [InlineData(-7)]
    [InlineData(1_000_001)]
    [InlineData(true)]
    public void Anything_else_counts_as_the_first_attempt(object? value)
    {
        RabbitMqHeaders.Attempt(With("x-attempt", value)).ShouldBe(1);
    }

    [Fact]
    public void A_message_without_headers_is_a_first_attempt()
    {
        RabbitMqHeaders.Attempt(null).ShouldBe(1);
        RabbitMqHeaders.Attempt(new Dictionary<string, object?>()).ShouldBe(1);
    }

    [Fact]
    public void The_correlation_id_is_decoded_from_bytes_as_the_worker_writes_it()
    {
        RabbitMqHeaders.CorrelationId(With("correlation-id", Encoding.UTF8.GetBytes("corr-42"))).ShouldBe("corr-42");
        RabbitMqHeaders.CorrelationId(With("correlation-id", "corr-43")).ShouldBe("corr-43");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(42)]
    public void A_missing_or_nonsense_correlation_id_is_just_absent(object? value)
    {
        RabbitMqHeaders.CorrelationId(With("correlation-id", value)).ShouldBeNull();
        RabbitMqHeaders.CorrelationId(null).ShouldBeNull();
    }

    [Fact]
    public void A_correlation_id_longer_than_any_real_one_is_dropped()
    {
        RabbitMqHeaders.CorrelationId(With("correlation-id", new string('x', 129))).ShouldBeNull();
        RabbitMqHeaders.CorrelationId(With("correlation-id", new string('x', 128))).ShouldNotBeNull();
    }
}
