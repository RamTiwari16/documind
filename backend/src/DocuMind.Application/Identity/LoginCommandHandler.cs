using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Identity;

namespace DocuMind.Application.Identity;

public sealed class LoginCommandHandler(
    IUserAccountService accounts,
    IAccessTokenService tokens,
    IAuthSettings settings,
    IAppDbContext db,
    IAuditTrail audit,
    IClock clock) : ICommandHandler<LoginCommand, AuthTokens>
{
    public async Task<Result<AuthTokens>> Handle(LoginCommand command, CancellationToken cancellationToken)
    {
        var check = await accounts.CheckCredentialsAsync(command.Email, command.Password, cancellationToken);

        if (check.Status != CredentialStatus.Succeeded || check.Account is not { } account)
        {
            await RecordFailureAsync(command.Email, check);
            return Result.Failure<AuthTokens>(IdentityErrors.InvalidCredentials);
        }

        var rawRefreshToken = RefreshTokenSecret.NewRaw();
        var refreshToken = RefreshToken.Issue(
            account.Id,
            Guid.NewGuid(), // every login is its own token family
            RefreshTokenSecret.Hash(rawRefreshToken),
            clock.UtcNow,
            settings.RefreshTokenLifetime);
        db.RefreshTokens.Add(refreshToken);

        audit.Record(new AuditEntry(
            AuditActions.LoginSucceeded, AuditOutcome.Success, account.Id, "User", account.Id.ToString()));

        // The credentials check has already counted this attempt (counter reset), so the audit row must not be lost if the client
        // goes away now: this save ignores the request's cancellation token.
        await db.SaveChangesAsync(CancellationToken.None);

        return new AuthTokens(tokens.Issue(account), rawRefreshToken, refreshToken.ExpiresAt, account.ToProfile());
    }

    private async Task RecordFailureAsync(string email, CredentialCheck check)
    {
        var reason = check.Status switch
        {
            CredentialStatus.LockedOut => "locked_out",
            CredentialStatus.Busy => "too_many_queued_attempts", // never shown to the client: the response is the same generic 401
            _ => "bad_credentials",
        };
        var userId = check.Account?.Id;

        audit.Record(new AuditEntry(
            AuditActions.LoginFailed,
            AuditOutcome.Failure,
            userId,
            "User",
            userId?.ToString(),
            $"reason={reason};email={PiiMask.Email(email)}"));

        if (check.LockoutStarted)
        {
            audit.Record(new AuditEntry(
                AuditActions.AccountLocked, AuditOutcome.Denied, userId, "User", userId?.ToString(), "reason=too_many_failed_attempts"));
        }

        // The failure (and a lock-out it started) is already counted in the database: its audit row must not be lost to a cancelled
        // request, so this save ignores the cancellation token.
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
