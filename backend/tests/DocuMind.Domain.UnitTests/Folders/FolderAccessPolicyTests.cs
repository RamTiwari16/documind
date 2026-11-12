using DocuMind.Domain.Contracts.Folders;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;

namespace DocuMind.Domain.UnitTests.Folders;

public class FolderAccessPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(FolderAccessLevel.Read)]
    [InlineData(FolderAccessLevel.Write)]
    public void Admin_can_read_and_write_every_folder_with_or_without_a_grant(FolderAccessLevel? grant)
    {
        var access = FolderAccessPolicy.Evaluate(Role.Admin, grant);

        access.CanRead.ShouldBeTrue();
        access.CanWrite.ShouldBeTrue();
    }

    [Fact]
    public void Manager_without_a_grant_has_no_access()
    {
        FolderAccessPolicy.Evaluate(Role.Manager, null).ShouldBe(FolderAccess.None);
    }

    [Fact]
    public void Manager_with_a_read_grant_can_read_but_not_write()
    {
        var access = FolderAccessPolicy.Evaluate(Role.Manager, FolderAccessLevel.Read);

        access.CanRead.ShouldBeTrue();
        access.CanWrite.ShouldBeFalse();
    }

    [Fact]
    public void Manager_with_a_write_grant_can_read_and_write()
    {
        var access = FolderAccessPolicy.Evaluate(Role.Manager, FolderAccessLevel.Write);

        access.CanRead.ShouldBeTrue();
        access.CanWrite.ShouldBeTrue();
    }

    [Fact]
    public void Viewer_without_a_grant_has_no_access()
    {
        FolderAccessPolicy.Evaluate(Role.Viewer, null).ShouldBe(FolderAccess.None);
    }

    [Fact]
    public void Viewer_with_a_read_grant_can_read_but_not_write()
    {
        var access = FolderAccessPolicy.Evaluate(Role.Viewer, FolderAccessLevel.Read);

        access.CanRead.ShouldBeTrue();
        access.CanWrite.ShouldBeFalse();
    }

    [Fact]
    public void Viewer_with_a_leftover_write_grant_still_cannot_write()
    {
        var access = FolderAccessPolicy.Evaluate(Role.Viewer, FolderAccessLevel.Write);

        access.CanRead.ShouldBeTrue();
        access.CanWrite.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FolderAccessLevel.Read)]
    [InlineData(FolderAccessLevel.Write)]
    public void An_undefined_role_has_no_access_whatever_the_grant(FolderAccessLevel? grant)
    {
        FolderAccessPolicy.Evaluate((Role)99, grant).ShouldBe(FolderAccess.None);
    }

    [Theory]
    [InlineData(Role.Admin, FolderAccessLevel.Read, true)]
    [InlineData(Role.Admin, FolderAccessLevel.Write, true)]
    [InlineData(Role.Manager, FolderAccessLevel.Read, true)]
    [InlineData(Role.Manager, FolderAccessLevel.Write, true)]
    [InlineData(Role.Viewer, FolderAccessLevel.Read, true)]
    [InlineData(Role.Viewer, FolderAccessLevel.Write, false)]
    public void Write_can_only_be_granted_to_roles_that_may_write(Role role, FolderAccessLevel level, bool expected)
    {
        FolderAccessPolicy.CanBeGranted(role, level).ShouldBe(expected);
    }

    [Fact]
    public void An_undefined_access_level_cannot_be_granted()
    {
        FolderAccessPolicy.CanBeGranted(Role.Admin, (FolderAccessLevel)42).ShouldBeFalse();
    }
}
