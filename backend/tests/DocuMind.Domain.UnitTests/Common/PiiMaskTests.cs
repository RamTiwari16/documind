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

    [Theory]
    [InlineData("x@evil.com;reason=locked_out;family_revoked=true")]
    [InlineData("x@evil.com<script>alert(1)</script>")]
    [InlineData("x@evil .com")]
    [InlineData("x@evil.com,other=1")]
    [InlineData("x@a=b.com")]
    public void A_domain_with_anything_but_letters_digits_dots_and_hyphens_is_fully_masked(string value)
    {
        // The domain is kept for readability, so it must not be able to carry text that looks like audit fields or markup.
        PiiMask.Email(value).ShouldBe("***");
    }

    [Fact]
    public void A_line_separator_in_the_domain_is_fully_masked()
    {
        PiiMask.Email("x@evil.com" + char.ConvertFromUtf32(0x2028) + "injected").ShouldBe("***");
    }

    [Theory]
    [InlineData("<script>@example.com")]
    [InlineData(";reason=x@example.com")]
    public void A_first_character_that_is_not_a_letter_or_digit_is_hidden_too(string value)
    {
        PiiMask.Email(value).ShouldBe("****@example.com");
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
