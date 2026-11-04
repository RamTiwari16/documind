using DocuMind.Application.Audit;
using DocuMind.Application.Folders;
using DocuMind.Application.Identity;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using FluentValidation.TestHelper;

namespace DocuMind.Application.UnitTests.Pipeline;

/// <summary>Acceptance criterion A10: every command has a validator, and the rules reject what they should.</summary>
public class ValidatorTests
{
    private static string Long(int n) => new('x', n);

    // --- identity -------------------------------------------------------------------------------------------------

    [Fact]
    public void Login_needs_an_email_and_a_password()
    {
        var validator = new LoginCommandValidator();

        validator.TestValidate(new LoginCommand("", "")).ShouldHaveValidationErrorFor(c => c.Email);
        validator.TestValidate(new LoginCommand("a@b.c", "")).ShouldHaveValidationErrorFor(c => c.Password);
        validator.TestValidate(new LoginCommand("a@b.c", "pw")).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void Login_caps_the_length_of_both_fields_so_huge_inputs_are_not_hashed()
    {
        var validator = new LoginCommandValidator();

        validator.TestValidate(new LoginCommand(Long(300), "pw")).ShouldHaveValidationErrorFor(c => c.Email);
        validator.TestValidate(new LoginCommand("a@b.c", Long(1000))).ShouldHaveValidationErrorFor(c => c.Password);
    }

    [Fact]
    public void Refresh_and_logout_tokens_have_a_length_limit()
    {
        new RefreshCommandValidator().TestValidate(new RefreshCommand(Long(500))).ShouldHaveValidationErrorFor(c => c.RefreshToken);
        new LogoutCommandValidator().TestValidate(new LogoutCommand(Long(500))).ShouldHaveValidationErrorFor(c => c.RefreshToken);
        new RefreshCommandValidator().TestValidate(new RefreshCommand(null)).ShouldNotHaveAnyValidationErrors();
        new LogoutCommandValidator().TestValidate(new LogoutCommand(null)).ShouldNotHaveAnyValidationErrors();
    }

    private static CreateUserCommand ValidUser() =>
        new("new.user@example.com", "New User", "Str0ng-Passw0rd!", Role.Viewer, "Legal", "en");

    [Fact]
    public void A_valid_new_user_passes()
    {
        new CreateUserCommandValidator().TestValidate(ValidUser()).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("a@b")]
    public void A_new_user_needs_a_real_looking_email(string email)
    {
        new CreateUserCommandValidator().TestValidate(ValidUser() with { Email = email }).ShouldHaveValidationErrorFor(c => c.Email);
    }

    [Fact]
    public void A_new_user_email_display_name_and_department_have_length_limits()
    {
        var validator = new CreateUserCommandValidator();

        validator.TestValidate(ValidUser() with { Email = Long(250) + "@example.com" }).ShouldHaveValidationErrorFor(c => c.Email);
        validator.TestValidate(ValidUser() with { DisplayName = "" }).ShouldHaveValidationErrorFor(c => c.DisplayName);
        validator.TestValidate(ValidUser() with { DisplayName = Long(101) }).ShouldHaveValidationErrorFor(c => c.DisplayName);
        validator.TestValidate(ValidUser() with { Department = Long(101) }).ShouldHaveValidationErrorFor(c => c.Department);
    }

    [Theory]
    [InlineData("short1A!")]
    [InlineData("")]
    public void A_new_user_password_must_be_at_least_12_characters(string password)
    {
        new CreateUserCommandValidator().TestValidate(ValidUser() with { Password = password }).ShouldHaveValidationErrorFor(c => c.Password);
    }

    [Fact]
    public void A_new_user_password_has_an_upper_limit()
    {
        new CreateUserCommandValidator().TestValidate(ValidUser() with { Password = Long(129) }).ShouldHaveValidationErrorFor(c => c.Password);
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("")]
    [InlineData("EN ")]
    public void A_new_user_language_must_be_en_or_hi(string language)
    {
        new CreateUserCommandValidator().TestValidate(ValidUser() with { Language = language }).ShouldHaveValidationErrorFor(c => c.Language);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("hi")]
    public void The_supported_languages_pass(string language)
    {
        new CreateUserCommandValidator().TestValidate(ValidUser() with { Language = language }).ShouldNotHaveValidationErrorFor(c => c.Language);
    }

    [Fact]
    public void A_new_user_needs_a_defined_role()
    {
        new CreateUserCommandValidator().TestValidate(ValidUser() with { Role = (Role)0 }).ShouldHaveValidationErrorFor(c => c.Role);
        new CreateUserCommandValidator().TestValidate(ValidUser() with { Role = (Role)77 }).ShouldHaveValidationErrorFor(c => c.Role);
    }

    [Fact]
    public void Changing_a_role_needs_a_user_and_a_defined_role()
    {
        var validator = new ChangeUserRoleCommandValidator();

        validator.TestValidate(new ChangeUserRoleCommand(Guid.Empty, Role.Admin)).ShouldHaveValidationErrorFor(c => c.UserId);
        validator.TestValidate(new ChangeUserRoleCommand(Guid.NewGuid(), (Role)9)).ShouldHaveValidationErrorFor(c => c.Role);
        validator.TestValidate(new ChangeUserRoleCommand(Guid.NewGuid(), Role.Viewer)).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(0, 10, true)]
    [InlineData(1, 0, true)]
    [InlineData(1, 201, true)]
    [InlineData(1, 200, false)]
    [InlineData(3, 1, false)]
    public void User_paging_is_bounded(int page, int pageSize, bool invalid)
    {
        new ListUsersQueryValidator().TestValidate(new ListUsersQuery(page, pageSize)).IsValid.ShouldBe(!invalid);
    }

    // --- folders --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_folder_needs_a_name(string name)
    {
        new CreateFolderCommandValidator().TestValidate(new CreateFolderCommand(name, null)).ShouldHaveValidationErrorFor(c => c.Name);
    }

    [Fact]
    public void A_folder_name_and_description_have_length_limits()
    {
        var validator = new CreateFolderCommandValidator();

        validator.TestValidate(new CreateFolderCommand(Long(Folder.MaxNameLength + 1), null)).ShouldHaveValidationErrorFor(c => c.Name);
        validator.TestValidate(new CreateFolderCommand("ok", Long(Folder.MaxDescriptionLength + 1))).ShouldHaveValidationErrorFor(c => c.Description);
        validator.TestValidate(new CreateFolderCommand("ok", null)).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void Folder_queries_need_a_folder_id()
    {
        new GetFolderQueryValidator().TestValidate(new GetFolderQuery(Guid.Empty)).ShouldHaveValidationErrorFor(q => q.FolderId);
        new GetFolderPermissionsQueryValidator().TestValidate(new GetFolderPermissionsQuery(Guid.Empty)).ShouldHaveValidationErrorFor(q => q.FolderId);
    }

    [Fact]
    public void Setting_permissions_rejects_an_empty_folder_id_and_a_missing_list()
    {
        var validator = new SetFolderPermissionsCommandValidator();

        validator.TestValidate(new SetFolderPermissionsCommand(Guid.Empty, [])).ShouldHaveValidationErrorFor(c => c.FolderId);
        validator.TestValidate(new SetFolderPermissionsCommand(Guid.NewGuid(), null!)).ShouldHaveValidationErrorFor(c => c.Grants);
    }

    [Fact]
    public void Setting_permissions_accepts_an_empty_list_which_means_remove_everyone()
    {
        new SetFolderPermissionsCommandValidator()
            .TestValidate(new SetFolderPermissionsCommand(Guid.NewGuid(), []))
            .ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void Setting_permissions_rejects_duplicate_users()
    {
        var user = Guid.NewGuid();
        var command = new SetFolderPermissionsCommand(
            Guid.NewGuid(), [new GrantRequest(user, FolderAccessLevel.Read), new GrantRequest(user, FolderAccessLevel.Write)]);

        new SetFolderPermissionsCommandValidator().TestValidate(command).ShouldHaveValidationErrorFor(c => c.Grants);
    }

    [Fact]
    public void Setting_permissions_rejects_empty_user_ids_and_undefined_levels()
    {
        var validator = new SetFolderPermissionsCommandValidator();

        validator.TestValidate(new SetFolderPermissionsCommand(Guid.NewGuid(), [new GrantRequest(Guid.Empty, FolderAccessLevel.Read)]))
            .IsValid.ShouldBeFalse();
        validator.TestValidate(new SetFolderPermissionsCommand(Guid.NewGuid(), [new GrantRequest(Guid.NewGuid(), (FolderAccessLevel)0)]))
            .IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Setting_permissions_caps_the_number_of_grants()
    {
        var grants = Enumerable.Range(0, SetFolderPermissionsCommandValidator.MaxGrants + 1)
            .Select(_ => new GrantRequest(Guid.NewGuid(), FolderAccessLevel.Read))
            .ToList();

        new SetFolderPermissionsCommandValidator()
            .TestValidate(new SetFolderPermissionsCommand(Guid.NewGuid(), grants))
            .ShouldHaveValidationErrorFor(c => c.Grants);
    }

    // --- audit ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 10, true)]
    [InlineData(1, 201, true)]
    [InlineData(1, 0, true)]
    [InlineData(1, 200, false)]
    public void Audit_paging_is_bounded(int page, int pageSize, bool invalid)
    {
        new ListAuditLogsQueryValidator().TestValidate(new ListAuditLogsQuery(Page: page, PageSize: pageSize)).IsValid.ShouldBe(!invalid);
    }

    [Fact]
    public void The_audit_date_range_cannot_end_before_it_starts()
    {
        var now = DateTimeOffset.UtcNow;
        var validator = new ListAuditLogsQueryValidator();

        validator.TestValidate(new ListAuditLogsQuery(From: now, To: now.AddHours(-1))).ShouldHaveValidationErrorFor(q => q.To);
        validator.TestValidate(new ListAuditLogsQuery(From: now.AddHours(-1), To: now)).ShouldNotHaveAnyValidationErrors();
        validator.TestValidate(new ListAuditLogsQuery(From: now)).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void The_audit_action_filter_has_a_length_limit()
    {
        new ListAuditLogsQueryValidator().TestValidate(new ListAuditLogsQuery(Action: Long(101))).ShouldHaveValidationErrorFor(q => q.Action);
    }
}
