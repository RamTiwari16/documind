using System.Data;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Identity;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Identity;

namespace DocuMind.Application.UnitTests.Identity;

/// <summary>Acceptance criteria A5 and A9 (user events), plus GET /api/me and the user list.</summary>
public class UserAdministrationHandlerTests
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private readonly FakeDb _db = new();
    private readonly RecordingAuditTrail _audit = new();
    private readonly FakeClock _clock = FakeClock.At2026();
    private readonly IUserAccountService _accounts = Substitute.For<IUserAccountService>();
    private readonly TestCurrentUser _admin = TestCurrentUser.As(Role.Admin);

    // --- GET /api/me ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Me_returns_the_profile_of_the_caller_without_the_security_stamp()
    {
        var account = Accounts.Make(Role.Viewer);
        _accounts.FindByIdAsync(account.Id, Arg.Any<CancellationToken>()).Returns(account);
        var sut = new GetCurrentUserQueryHandler(TestCurrentUser.As(Role.Viewer, account.Id), _accounts);

        var result = await sut.Handle(new GetCurrentUserQuery(), CancellationToken.None);

        result.Value.ShouldBe(account.ToProfile());
        typeof(UserProfile).GetProperties().ShouldNotContain(p => p.Name == nameof(UserAccount.SecurityStamp));
    }

    [Fact]
    public async Task Me_for_a_user_that_no_longer_exists_is_unauthorized()
    {
        var id = Guid.NewGuid();
        _accounts.FindByIdAsync(id, Arg.Any<CancellationToken>()).Returns((UserAccount?)null);
        var sut = new GetCurrentUserQueryHandler(TestCurrentUser.As(Role.Viewer, id), _accounts);

        var result = await sut.Handle(new GetCurrentUserQuery(), CancellationToken.None);

        result.Error.Type.ShouldBe(ErrorType.Unauthorized);
    }

    // --- GET /api/admin/users --------------------------------------------------------------------------------------

    [Fact]
    public async Task Listing_users_returns_profiles_page_by_page()
    {
        var accounts = new[] { Accounts.Make(Role.Admin), Accounts.Make(Role.Viewer) };
        _accounts.ListAsync(2, 10, Arg.Any<CancellationToken>()).Returns(new PagedResult<UserAccount>(accounts, 2, 10, 12));

        var result = await new ListUsersQueryHandler(_accounts).Handle(new ListUsersQuery(2, 10), CancellationToken.None);

        result.Value.Items.ShouldBe(accounts.Select(a => a.ToProfile()));
        result.Value.TotalCount.ShouldBe(12);
        result.Value.Page.ShouldBe(2);
    }

    // --- POST /api/admin/users ---------------------------------------------------------------------------------------

    private CreateUserCommandHandler CreateSut() => new(_accounts, _db.Context, _audit, _admin);

    private static CreateUserCommand NewUserCommand() =>
        new("new.user@example.com", "New User", "Str0ng-Passw0rd!", Role.Manager, "Legal", "hi");

    [Fact]
    public async Task Creating_a_user_returns_the_profile_and_audits_it_in_the_same_transaction()
    {
        var created = Accounts.Make(Role.Manager, "new.user@example.com");
        _accounts.CreateAsync(Arg.Any<NewUser>(), Arg.Any<CancellationToken>()).Returns(Result.Success(created));

        var result = await CreateSut().Handle(NewUserCommand(), CancellationToken.None);

        result.Value.ShouldBe(created.ToProfile());
        await _accounts.Received(1).CreateAsync(
            Arg.Is<NewUser>(u => u.Email == "new.user@example.com" && u.Role == Role.Manager && u.Language == "hi"),
            Arg.Any<CancellationToken>());
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.UserCreated);
        entry.UserId.ShouldBe(_admin.UserId);
        entry.ResourceType.ShouldBe("User");
        entry.ResourceId.ShouldBe(created.Id.ToString());
        _db.SaveCalls.ShouldBe(1);
        _db.TransactionWasCommitted.ShouldBeTrue();
    }

    [Fact]
    public async Task The_audit_row_for_a_new_user_has_a_masked_email_and_no_password()
    {
        _accounts.CreateAsync(Arg.Any<NewUser>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(Accounts.Make(Role.Manager, "new.user@example.com")));

        await CreateSut().Handle(NewUserCommand(), CancellationToken.None);

        var details = _audit.Entries.Single().Details.ShouldNotBeNull();
        details.ShouldContain("n***@example.com");
        details.ShouldContain("Manager");
        details.ShouldNotContain("new.user");
        details.ShouldNotContain("Str0ng-Passw0rd!");
    }

    [Fact]
    public async Task A_duplicate_email_is_a_conflict_with_no_audit_row_and_no_commit()
    {
        _accounts.CreateAsync(Arg.Any<NewUser>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<UserAccount>(IdentityErrors.EmailTaken));

        var result = await CreateSut().Handle(NewUserCommand(), CancellationToken.None);

        result.Error.ShouldBe(IdentityErrors.EmailTaken);
        _audit.Entries.ShouldBeEmpty();
        _db.SaveCalls.ShouldBe(0);
        _db.TransactionWasCommitted.ShouldBeFalse();
    }

    // --- PUT /api/admin/users/{id}/role --------------------------------------------------------------------------------

    private ChangeUserRoleCommandHandler RoleSut() => new(_accounts, _db.Context, _audit, _admin, _clock);

    private (UserAccount Account, RefreshToken Token) GivenUser(Role role)
    {
        var account = Accounts.Make(role);
        _accounts.FindByIdAsync(account.Id, Arg.Any<CancellationToken>()).Returns(account);
        _accounts.ChangeRoleAsync(account.Id, Arg.Any<Role>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var token = RefreshToken.Issue(account.Id, Guid.NewGuid(), "hash", _clock.UtcNow, Lifetime);
        _db.RefreshTokens.Add(token);
        return (account, token);
    }

    [Fact]
    public async Task Changing_a_role_updates_it_audits_it_and_ends_the_users_sessions()
    {
        var (account, token) = GivenUser(Role.Viewer);

        var result = await RoleSut().Handle(new ChangeUserRoleCommand(account.Id, Role.Manager), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _accounts.Received(1).ChangeRoleAsync(account.Id, Role.Manager, Arg.Any<CancellationToken>());
        token.IsRevoked.ShouldBeTrue();
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.UserRoleChanged);
        entry.UserId.ShouldBe(_admin.UserId);
        entry.ResourceId.ShouldBe(account.Id.ToString());
        entry.Details.ShouldNotBeNull().ShouldContain("Viewer");
        entry.Details.ShouldContain("Manager");
        _db.TransactionWasCommitted.ShouldBeTrue();
    }

    [Fact]
    public async Task Role_changes_run_in_a_serializable_transaction_so_two_admins_cannot_demote_each_other_at_once()
    {
        var (account, _) = GivenUser(Role.Viewer);

        await RoleSut().Handle(new ChangeUserRoleCommand(account.Id, Role.Manager), CancellationToken.None);

        _db.Isolation.ShouldBe([IsolationLevel.Serializable]);
    }

    [Fact]
    public async Task Changing_the_role_of_an_unknown_user_is_not_found()
    {
        var id = Guid.NewGuid();
        _accounts.FindByIdAsync(id, Arg.Any<CancellationToken>()).Returns((UserAccount?)null);

        var result = await RoleSut().Handle(new ChangeUserRoleCommand(id, Role.Viewer), CancellationToken.None);

        result.Error.ShouldBe(IdentityErrors.UserNotFound);
        _audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Setting_the_role_a_user_already_has_changes_nothing()
    {
        var (account, token) = GivenUser(Role.Manager);

        var result = await RoleSut().Handle(new ChangeUserRoleCommand(account.Id, Role.Manager), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _accounts.DidNotReceiveWithAnyArgs().ChangeRoleAsync(default, default, default);
        token.IsRevoked.ShouldBeFalse();
        _audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_last_admin_cannot_be_demoted()
    {
        var (account, token) = GivenUser(Role.Admin);
        _accounts.CountInRoleAsync(Role.Admin, Arg.Any<CancellationToken>()).Returns(1);

        var result = await RoleSut().Handle(new ChangeUserRoleCommand(account.Id, Role.Viewer), CancellationToken.None);

        result.Error.ShouldBe(IdentityErrors.LastAdmin);
        await _accounts.DidNotReceiveWithAnyArgs().ChangeRoleAsync(default, default, default);
        token.IsRevoked.ShouldBeFalse();
        _audit.Entries.ShouldBeEmpty();
        _db.TransactionWasCommitted.ShouldBeFalse();
    }

    [Fact]
    public async Task An_admin_can_be_demoted_while_another_admin_remains()
    {
        var (account, _) = GivenUser(Role.Admin);
        _accounts.CountInRoleAsync(Role.Admin, Arg.Any<CancellationToken>()).Returns(2);

        var result = await RoleSut().Handle(new ChangeUserRoleCommand(account.Id, Role.Manager), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Promoting_someone_to_admin_does_not_trigger_the_last_admin_check()
    {
        var (account, _) = GivenUser(Role.Viewer);

        var result = await RoleSut().Handle(new ChangeUserRoleCommand(account.Id, Role.Admin), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _accounts.DidNotReceiveWithAnyArgs().CountInRoleAsync(default, default);
    }

    [Fact]
    public async Task Only_the_target_users_tokens_are_revoked()
    {
        var (account, _) = GivenUser(Role.Viewer);
        var bystander = RefreshToken.Issue(Guid.NewGuid(), Guid.NewGuid(), "other", _clock.UtcNow, Lifetime);
        _db.RefreshTokens.Add(bystander);

        await RoleSut().Handle(new ChangeUserRoleCommand(account.Id, Role.Manager), CancellationToken.None);

        bystander.IsRevoked.ShouldBeFalse();
    }
}
