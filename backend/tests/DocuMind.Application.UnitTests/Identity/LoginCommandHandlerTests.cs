using DocuMind.Application.Contracts.Audit;
using DocuMind.Application.Identity;
using DocuMind.Application.UnitTests.TestSupport;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Identity;

namespace DocuMind.Application.UnitTests.Identity;

/// <summary>Acceptance criteria A1 and A9 (login events).</summary>
public class LoginCommandHandlerTests
{
    private const string Email = "ram.tiwari@example.com";
    private const string Password = "Correct-Horse-9!";

    private readonly FakeDb _db = new();
    private readonly RecordingAuditTrail _audit = new();
    private readonly FakeClock _clock = FakeClock.At2026();
    private readonly IUserAccountService _accounts = Substitute.For<IUserAccountService>();
    private readonly IAccessTokenService _tokens = Substitute.For<IAccessTokenService>();

    public LoginCommandHandlerTests()
    {
        _tokens.Issue(Arg.Any<UserAccount>()).Returns(new AccessToken("signed.jwt.value", _clock.UtcNow.AddMinutes(15)));
    }

    private LoginCommandHandler Sut() =>
        new(_accounts, _tokens, FixedAuthSettings.SevenDays(), _db.Context, _audit, _clock);

    private void GivenCredentials(CredentialCheck check) =>
        _accounts.CheckCredentialsAsync(Email, Password, Arg.Any<CancellationToken>()).Returns(check);

    private Task<DocuMind.Domain.Common.Result<AuthTokens>> Login(string password = Password) =>
        Sut().Handle(new LoginCommand(Email, password), CancellationToken.None);

    [Fact]
    public async Task Valid_credentials_return_an_access_token_a_refresh_token_and_the_profile()
    {
        var account = Accounts.Make(Role.Manager, Email);
        GivenCredentials(new CredentialCheck(CredentialStatus.Succeeded, account));

        var result = await Login();

        result.IsSuccess.ShouldBeTrue();
        result.Value.AccessToken.Value.ShouldBe("signed.jwt.value");
        result.Value.User.ShouldBe(account.ToProfile());
        RefreshTokenSecret.LooksValid(result.Value.RefreshToken).ShouldBeTrue();
        result.Value.RefreshTokenExpiresAt.ShouldBe(_clock.UtcNow.AddDays(7));
    }

    [Fact]
    public async Task The_refresh_token_is_stored_only_as_a_hash()
    {
        GivenCredentials(new CredentialCheck(CredentialStatus.Succeeded, Accounts.Make(Role.Viewer, Email)));

        var result = await Login();

        var stored = _db.RefreshTokens.ShouldHaveSingleItem();
        stored.TokenHash.ShouldBe(RefreshTokenSecret.Hash(result.Value.RefreshToken));
        stored.TokenHash.ShouldNotBe(result.Value.RefreshToken);
        stored.IsActive(_clock.UtcNow).ShouldBeTrue();
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Every_login_starts_a_new_token_family()
    {
        var account = Accounts.Make(Role.Viewer, Email);
        GivenCredentials(new CredentialCheck(CredentialStatus.Succeeded, account));

        await Login();
        await Login();

        _db.RefreshTokens.Count.ShouldBe(2);
        _db.RefreshTokens.Select(t => t.FamilyId).Distinct().Count().ShouldBe(2);
        _db.RefreshTokens.ShouldAllBe(t => t.UserId == account.Id);
    }

    [Fact]
    public async Task A_successful_login_is_audited_for_that_user()
    {
        var account = Accounts.Make(Role.Admin, Email);
        GivenCredentials(new CredentialCheck(CredentialStatus.Succeeded, account));

        await Login();

        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.LoginSucceeded);
        entry.Outcome.ShouldBe(AuditOutcome.Success);
        entry.UserId.ShouldBe(account.Id);
    }

    [Fact]
    public async Task A_wrong_password_returns_the_generic_error_and_no_tokens()
    {
        GivenCredentials(new CredentialCheck(CredentialStatus.InvalidCredentials, Accounts.Make(Role.Viewer, Email)));

        var result = await Login();

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(IdentityErrors.InvalidCredentials);
        _db.RefreshTokens.ShouldBeEmpty();
        _tokens.DidNotReceiveWithAnyArgs().Issue(default!);
    }

    [Fact]
    public async Task A_wrong_password_for_a_known_user_is_audited_with_the_user_and_a_masked_email()
    {
        var account = Accounts.Make(Role.Viewer, Email);
        GivenCredentials(new CredentialCheck(CredentialStatus.InvalidCredentials, account));

        await Login();

        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.LoginFailed);
        entry.Outcome.ShouldBe(AuditOutcome.Failure);
        entry.UserId.ShouldBe(account.Id);
        entry.Details.ShouldNotBeNull().ShouldContain("bad_credentials");
        entry.Details.ShouldContain("r***@example.com");
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task An_unknown_email_gives_the_same_error_and_is_audited_without_a_user()
    {
        GivenCredentials(new CredentialCheck(CredentialStatus.InvalidCredentials, null));

        var result = await Login();

        result.Error.ShouldBe(IdentityErrors.InvalidCredentials);
        var entry = _audit.Entries.ShouldHaveSingleItem();
        entry.UserId.ShouldBeNull();
        entry.Action.ShouldBe(AuditActions.LoginFailed);
    }

    [Fact]
    public async Task A_locked_account_gets_the_same_error_as_a_wrong_password()
    {
        var account = Accounts.Make(Role.Viewer, Email, locked: true);
        GivenCredentials(new CredentialCheck(CredentialStatus.LockedOut, account));

        var result = await Login();

        result.Error.ShouldBe(IdentityErrors.InvalidCredentials);
        _db.RefreshTokens.ShouldBeEmpty();
        _audit.Entries.ShouldHaveSingleItem().Details.ShouldNotBeNull().ShouldContain("locked_out");
    }

    [Fact]
    public async Task The_attempt_that_starts_a_lockout_audits_the_lockout_as_well()
    {
        var account = Accounts.Make(Role.Viewer, Email, locked: true);
        GivenCredentials(new CredentialCheck(CredentialStatus.LockedOut, account, LockoutStarted: true));

        await Login();

        _audit.Entries.Select(e => e.Action).ShouldBe([AuditActions.LoginFailed, AuditActions.AccountLocked]);
        _db.SaveCalls.ShouldBe(1);
    }

    [Fact]
    public async Task An_attempt_refused_for_waiting_too_long_gets_the_same_error_but_its_own_audit_reason()
    {
        var account = Accounts.Make(Role.Viewer, Email);
        GivenCredentials(new CredentialCheck(CredentialStatus.Busy, account));

        var result = await Login();

        result.Error.ShouldBe(IdentityErrors.InvalidCredentials); // the client cannot tell it from a wrong password
        _db.RefreshTokens.ShouldBeEmpty();
        _tokens.DidNotReceiveWithAnyArgs().Issue(default!);
        var entry = _audit.Entries.ShouldHaveSingleItem(); // and it never starts a lock-out
        entry.Action.ShouldBe(AuditActions.LoginFailed);
        entry.Details.ShouldNotBeNull().ShouldContain("too_many_queued_attempts");
    }

    [Theory]
    [InlineData(CredentialStatus.Succeeded)]
    [InlineData(CredentialStatus.InvalidCredentials)]
    [InlineData(CredentialStatus.LockedOut)]
    public async Task The_audit_row_is_saved_even_when_the_request_was_cancelled_after_the_attempt_was_counted(CredentialStatus status)
    {
        // The credentials check has already counted the attempt (failure, lock-out or counter reset) by the time the audit row is
        // saved, so a client that goes away at that moment must not make the count and the audit trail disagree.
        GivenCredentials(new CredentialCheck(status, Accounts.Make(Role.Viewer, Email), LockoutStarted: status == CredentialStatus.LockedOut));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Sut().Handle(new LoginCommand(Email, Password), cancelled.Token);

        await _db.Context.Received(1).SaveChangesAsync(CancellationToken.None);
        _audit.Entries.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(CredentialStatus.InvalidCredentials, false)]
    [InlineData(CredentialStatus.InvalidCredentials, true)]
    [InlineData(CredentialStatus.LockedOut, false)]
    [InlineData(CredentialStatus.Busy, true)]
    public async Task Audit_rows_never_contain_the_password_or_the_clear_email(CredentialStatus status, bool known)
    {
        var account = known ? Accounts.Make(Role.Viewer, Email) : null;
        GivenCredentials(new CredentialCheck(status, account, LockoutStarted: status == CredentialStatus.LockedOut));

        await Login();

        foreach (var entry in _audit.Entries)
        {
            var text = $"{entry.Action}|{entry.ResourceType}|{entry.ResourceId}|{entry.Details}";
            text.ShouldNotContain(Password);
            text.ShouldNotContain(Email);
            text.ShouldNotContain("ram.tiwari");
        }
    }
}
