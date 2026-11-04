using System.Data;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Abstractions.Messaging;
using DocuMind.Application.Contracts.Audit;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Audit;
using DocuMind.Domain.Contracts.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Identity;

public sealed class GetCurrentUserQueryHandler(ICurrentUser currentUser, IUserAccountService accounts)
    : IQueryHandler<GetCurrentUserQuery, UserProfile>
{
    public async Task<Result<UserProfile>> Handle(GetCurrentUserQuery query, CancellationToken cancellationToken)
    {
        if (!currentUser.TryGetActor(out var id, out _))
        {
            return Result.Failure<UserProfile>(CommonErrors.NotSignedIn);
        }

        // A valid token for a user that no longer exists is not "signed in".
        var account = await accounts.FindByIdAsync(id, cancellationToken);
        return account is null
            ? Result.Failure<UserProfile>(CommonErrors.NotSignedIn)
            : Result.Success(account.ToProfile());
    }
}

public sealed class ListUsersQueryHandler(IUserAccountService accounts) : IQueryHandler<ListUsersQuery, PagedResult<UserProfile>>
{
    public async Task<Result<PagedResult<UserProfile>>> Handle(ListUsersQuery query, CancellationToken cancellationToken)
    {
        var page = await accounts.ListAsync(query.Page, query.PageSize, cancellationToken);
        return new PagedResult<UserProfile>(
            page.Items.Select(a => a.ToProfile()).ToList(), page.Page, page.PageSize, page.TotalCount);
    }
}

public sealed class CreateUserCommandHandler(
    IUserAccountService accounts,
    IAppDbContext db,
    IAuditTrail audit,
    ICurrentUser currentUser) : ICommandHandler<CreateUserCommand, UserProfile>
{
    public async Task<Result<UserProfile>> Handle(CreateUserCommand command, CancellationToken cancellationToken)
    {
        // Identity saves the user itself; the transaction makes "user created" and its audit row succeed or fail together.
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        var created = await accounts.CreateAsync(
            new NewUser(command.Email.Trim(), command.DisplayName.Trim(), command.Password, command.Role, command.Department.Trim(), command.Language),
            cancellationToken);
        if (created.IsFailure)
        {
            return Result.Failure<UserProfile>(created.Error);
        }

        var account = created.Value;
        audit.Record(new AuditEntry(
            AuditActions.UserCreated,
            AuditOutcome.Success,
            currentUser.UserId,
            "User",
            account.Id.ToString(),
            $"role={RoleNames.ToName(account.Role)};email={PiiMask.Email(account.Email)}"));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return account.ToProfile();
    }
}

public sealed class ChangeUserRoleCommandHandler(
    IUserAccountService accounts,
    IAppDbContext db,
    IAuditTrail audit,
    ICurrentUser currentUser,
    IClock clock) : ICommandHandler<ChangeUserRoleCommand>
{
    public async Task<Result> Handle(ChangeUserRoleCommand command, CancellationToken cancellationToken)
    {
        // Serializable: two admins demoting each other at the same moment cannot both pass the "last admin" check.
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var account = await accounts.FindByIdAsync(command.UserId, cancellationToken);
        if (account is null)
        {
            return Result.Failure(IdentityErrors.UserNotFound);
        }

        if (account.Role == command.Role)
        {
            return Result.Success();
        }

        if (account.Role == Role.Admin && await accounts.CountInRoleAsync(Role.Admin, cancellationToken) <= 1)
        {
            return Result.Failure(IdentityErrors.LastAdmin);
        }

        var changed = await accounts.ChangeRoleAsync(account.Id, command.Role, cancellationToken);
        if (changed.IsFailure)
        {
            return changed;
        }

        // Sessions that were opened under the old role must not survive it.
        var now = clock.UtcNow;
        var sessions = await db.RefreshTokens
            .Where(t => t.UserId == account.Id && t.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var session in sessions)
        {
            session.Revoke(now);
        }

        audit.Record(new AuditEntry(
            AuditActions.UserRoleChanged,
            AuditOutcome.Success,
            currentUser.UserId,
            "User",
            account.Id.ToString(),
            $"from={RoleNames.ToName(account.Role)};to={RoleNames.ToName(command.Role)};sessions_revoked={sessions.Count}"));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return Result.Success();
    }
}
