using DocuMind.Domain.Common;
using DocuMind.Domain.Memories;

namespace DocuMind.Domain.UnitTests.Memories;

/// <summary>
/// Acceptance criteria N1 and N3 (domain half): a memory is short, one user's own, and never holds personal data. Spec component 5:
/// "PII is never stored; max 20 memories per user".
/// </summary>
public class UserMemoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid Owner = Guid.NewGuid();

    [Fact]
    public void Create_records_the_owner_the_text_and_when()
    {
        var result = UserMemory.Create(Owner, "Prefers short answers", Now);

        result.IsSuccess.ShouldBeTrue();
        result.Value.UserId.ShouldBe(Owner);
        result.Value.Text.ShouldBe("Prefers short answers");
        result.Value.CreatedAt.ShouldBe(Now);
        result.Value.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public void Create_trims_the_text()
    {
        UserMemory.Create(Owner, "  Prefers short answers \n", Now).Value.Text.ShouldBe("Prefers short answers");
    }

    [Fact]
    public void Every_memory_gets_its_own_id()
    {
        var first = UserMemory.Create(Owner, "one", Now).Value;
        var second = UserMemory.Create(Owner, "one", Now).Value;

        first.Id.ShouldNotBe(second.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\t")]
    public void Create_rejects_a_blank_text(string? text)
    {
        var result = UserMemory.Create(Owner, text, Now);

        result.IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Create_accepts_a_text_of_exactly_the_longest_length()
    {
        UserMemory.Create(Owner, new string('a', MemoryRules.MaxLength), Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Create_does_not_count_surrounding_white_space_towards_the_limit()
    {
        UserMemory.Create(Owner, "  " + new string('a', MemoryRules.MaxLength) + "  ", Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Create_rejects_a_text_one_character_over_the_limit()
    {
        UserMemory.Create(Owner, new string('a', MemoryRules.MaxLength + 1), Now).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("My e-mail is asha.rao@example.com")]
    [InlineData("Call me on +91 98765 43210")]
    [InlineData("My Aadhaar is 2345 6789 0123")]
    [InlineData("My PAN is ABCDE1234F")]
    [InlineData("my pan is abcde1234f")]
    public void Create_rejects_a_text_with_personal_data_and_creates_nothing(string text)
    {
        var result = UserMemory.Create(Owner, text, Now);

        result.IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void A_failed_create_carries_an_error_and_no_value()
    {
        var result = UserMemory.Create(Owner, "x@y.co", Now);

        result.Error.ShouldNotBe(Error.None);
        Should.Throw<InvalidOperationException>(() => result.Value);
    }

    [Fact]
    public void The_not_found_error_is_the_same_for_someone_elses_memory_and_an_unknown_one()
    {
        // One error object serves both cases, so the answer cannot tell them apart (no existence oracle).
        MemoryErrors.NotFound.Type.ShouldBe(ErrorType.NotFound);
        MemoryErrors.NotFound.Code.ShouldNotBeNullOrWhiteSpace();
    }
}
