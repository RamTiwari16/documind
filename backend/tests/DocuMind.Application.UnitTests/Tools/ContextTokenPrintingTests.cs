using DocuMind.Application.Contracts.Tools;

namespace DocuMind.Application.UnitTests.Tools;

/// <summary>A context token is a secret: printing it (a log line, a test failure message, a debugger) must not show its value.</summary>
public class ContextTokenPrintingTests
{
    [Fact]
    public void Printing_a_context_token_does_not_print_its_value()
    {
        var token = new ContextToken("ctx.SECRET.value", new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero));

        token.ToString().ShouldNotContain("SECRET");
        $"{token}".ShouldNotContain("ctx.");
    }

    [Fact]
    public void The_value_is_still_there_for_the_one_place_that_needs_it()
    {
        new ContextToken("abc", DateTimeOffset.UnixEpoch).Value.ShouldBe("abc");
    }
}
