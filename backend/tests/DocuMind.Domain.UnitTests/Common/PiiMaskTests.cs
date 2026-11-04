using DocuMind.Domain.Common;

namespace DocuMind.Domain.UnitTests.Common;

public class PiiMaskTests
{
    [Theory]
    [InlineData("ram.tiwari@example.com", "r***@example.com")]
    [InlineData("a@b.in", "a***@b.in")]
    [InlineData("  Admin@DocuMind.local ", "A***@DocuMind.local")]
    public void Email_keeps_only_the_first_letter_and_the_domain(string email, string expected)
    {
        PiiMask.Email(email).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-email")]
    [InlineData("@example.com")]
    [InlineData("user@")]
    public void Anything_that_is_not_an_email_is_fully_masked(string? value)
    {
        PiiMask.Email(value).ShouldBe("***");
    }

    [Fact]
    public void A_very_long_value_cannot_inflate_the_audit_row()
    {
        var masked = PiiMask.Email(new string('x', 5000) + "@example.com");

        masked.Length.ShouldBeLessThan(300);
    }

    [Fact]
    public void The_masked_value_never_contains_the_original_local_part()
    {
        PiiMask.Email("supersecretname@example.com").ShouldNotContain("supersecretname");
    }
}
