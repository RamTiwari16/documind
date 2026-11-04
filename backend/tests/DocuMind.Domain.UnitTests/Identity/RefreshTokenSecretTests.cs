using DocuMind.Domain.Identity;

namespace DocuMind.Domain.UnitTests.Identity;

public class RefreshTokenSecretTests
{
    [Fact]
    public void New_tokens_are_unique_url_safe_and_carry_256_bits()
    {
        var tokens = Enumerable.Range(0, 50).Select(_ => RefreshTokenSecret.NewRaw()).ToArray();

        tokens.Distinct().Count().ShouldBe(50);
        tokens.ShouldAllBe(t => t.Length == 43);
        tokens.ShouldAllBe(t => t.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'));
    }

    [Fact]
    public void Hash_is_deterministic_lower_case_hex_of_64_characters()
    {
        var first = RefreshTokenSecret.Hash("abc");
        var second = RefreshTokenSecret.Hash("abc");

        first.ShouldBe(second);
        first.ShouldBe("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    }

    [Fact]
    public void Different_tokens_have_different_hashes_and_the_hash_hides_the_token()
    {
        var raw = RefreshTokenSecret.NewRaw();

        RefreshTokenSecret.Hash(raw).ShouldNotBe(RefreshTokenSecret.Hash(RefreshTokenSecret.NewRaw()));
        RefreshTokenSecret.Hash(raw).ShouldNotContain(raw);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Hash_rejects_an_empty_token(string? raw)
    {
        Should.Throw<ArgumentException>(() => RefreshTokenSecret.Hash(raw!));
    }

    [Fact]
    public void LooksValid_accepts_a_generated_token_and_rejects_junk()
    {
        RefreshTokenSecret.LooksValid(RefreshTokenSecret.NewRaw()).ShouldBeTrue();
        RefreshTokenSecret.LooksValid(null).ShouldBeFalse();
        RefreshTokenSecret.LooksValid("").ShouldBeFalse();
        RefreshTokenSecret.LooksValid("too short").ShouldBeFalse();
        RefreshTokenSecret.LooksValid(new string('a', 500)).ShouldBeFalse();
        RefreshTokenSecret.LooksValid(RefreshTokenSecret.NewRaw() + "!").ShouldBeFalse();
    }
}
