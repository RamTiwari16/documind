using DocuMind.Domain.Folders;

namespace DocuMind.Domain.UnitTests.Folders;

public class FolderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly Guid Creator = Guid.NewGuid();

    [Fact]
    public void Create_trims_the_name_and_description_and_records_who_and_when()
    {
        var result = Folder.Create("  RBI Circulars  ", "  Public circulars  ", Creator, Now);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Name.ShouldBe("RBI Circulars");
        result.Value.Description.ShouldBe("Public circulars");
        result.Value.CreatedBy.ShouldBe(Creator);
        result.Value.CreatedAt.ShouldBe(Now);
        result.Value.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public void Create_treats_a_missing_description_as_empty()
    {
        Folder.Create("Policies", null, Creator, Now).Value.Description.ShouldBe(string.Empty);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_rejects_a_blank_name(string? name)
    {
        var result = Folder.Create(name, null, Creator, Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("Folder.NameRequired");
    }

    [Fact]
    public void Create_rejects_a_name_longer_than_the_limit()
    {
        var result = Folder.Create(new string('a', Folder.MaxNameLength + 1), null, Creator, Now);

        result.Error.Code.ShouldBe("Folder.NameTooLong");
    }

    [Fact]
    public void Create_rejects_a_description_longer_than_the_limit()
    {
        var result = Folder.Create("Policies", new string('a', Folder.MaxDescriptionLength + 1), Creator, Now);

        result.Error.Code.ShouldBe("Folder.DescriptionTooLong");
    }

    [Fact]
    public void Create_accepts_names_and_descriptions_exactly_at_the_limit()
    {
        Folder.Create(new string('a', Folder.MaxNameLength), new string('b', Folder.MaxDescriptionLength), Creator, Now)
            .IsSuccess.ShouldBeTrue();
    }
}
