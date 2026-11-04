using DocuMind.Application.Abstractions;
using DocuMind.Application.Identity;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// ASP.NET Core Identity behind the Application port. Passwords, lock-out counting and role storage all go through
/// <see cref="UserManager{TUser}"/>; nothing here stores or logs a password.
/// </summary>
public sealed class UserAccountService(
    UserManager<ApplicationUser> users,
    AppDbContext db,
    IClock clock,
    IPasswordHasher<ApplicationUser> hasher) : IUserAccountService
{
    // Verified against when the email is unknown (or the account is locked), so every login attempt spends about the
    // same time hashing and "does this email exist?" cannot be read from response timing.
    private static readonly string DummyHash = new PasswordHasher<ApplicationUser>().HashPassword(null!, "documind-timing-equaliser-1A");

    public async Task<CredentialCheck> CheckCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        var user = await users.FindByEmailAsync(email);
        var account = user is null ? null : await ToAccountAsync(user, cancellationToken);

        if (user is null || account is null)
        {
            BurnPasswordTime(password);
            return new CredentialCheck(CredentialStatus.InvalidCredentials, null);
        }

        if (account.IsLockedOut)
        {
            BurnPasswordTime(password);
            return new CredentialCheck(CredentialStatus.LockedOut, account);
        }

        if (await users.CheckPasswordAsync(user, password))
        {
            await users.ResetAccessFailedCountAsync(user);
            return new CredentialCheck(CredentialStatus.Succeeded, account);
        }

        await users.AccessFailedAsync(user);
        if (await users.IsLockedOutAsync(user))
        {
            return new CredentialCheck(CredentialStatus.LockedOut, account with { IsLockedOut = true }, LockoutStarted: true);
        }

        return new CredentialCheck(CredentialStatus.InvalidCredentials, account);
    }

    public async Task<UserAccount?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await Query(id).FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : Map(row);
    }

    public async Task<PagedResult<UserAccount>> ListAsync(int page, int pageSize, CancellationToken cancellationToken)
    {
        var query = Query();
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(r => r.User.Email)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<UserAccount>(rows.Select(Map).OfType<UserAccount>().ToList(), page, pageSize, total);
    }

    public async Task<Result<UserAccount>> CreateAsync(NewUser user, CancellationToken cancellationToken)
    {
        var appUser = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = user.Email,
            Email = user.Email,
            DisplayName = user.DisplayName,
            Department = user.Department,
            Language = user.Language,
            CreatedAt = clock.UtcNow,
        };

        var created = await users.CreateAsync(appUser, user.Password);
        if (!created.Succeeded)
        {
            return Result.Failure<UserAccount>(MapIdentityErrors(created.Errors));
        }

        var roleAdded = await users.AddToRoleAsync(appUser, RoleNames.ToName(user.Role));
        if (!roleAdded.Succeeded)
        {
            // The caller's transaction is not committed, so the half-created user disappears with it.
            return Result.Failure<UserAccount>(Error.Failure("User.RoleAssignmentFailed", "The role could not be assigned."));
        }

        var account = await ToAccountAsync(appUser, cancellationToken);
        return account is null
            ? Result.Failure<UserAccount>(Error.Failure("User.CreateFailed", "The user could not be read back."))
            : Result.Success(account);
    }

    public async Task<Result> ChangeRoleAsync(Guid id, Role role, CancellationToken cancellationToken)
    {
        var user = await users.FindByIdAsync(id.ToString());
        if (user is null)
        {
            return Result.Failure(IdentityErrors.UserNotFound);
        }

        // One role per user: replace whatever is there.
        var current = await users.GetRolesAsync(user);
        if (current.Count > 0)
        {
            var removed = await users.RemoveFromRolesAsync(user, current);
            if (!removed.Succeeded)
            {
                return Result.Failure(Error.Failure("User.RoleChangeFailed", "The role could not be changed."));
            }
        }

        var added = await users.AddToRoleAsync(user, RoleNames.ToName(role));
        if (!added.Succeeded)
        {
            return Result.Failure(Error.Failure("User.RoleChangeFailed", "The role could not be changed."));
        }

        // New stamp: every access token issued under the old role is rejected from now on.
        var stamped = await users.UpdateSecurityStampAsync(user);
        return stamped.Succeeded
            ? Result.Success()
            : Result.Failure(Error.Failure("User.RoleChangeFailed", "The sessions could not be ended."));
    }

    public Task<int> CountInRoleAsync(Role role, CancellationToken cancellationToken)
    {
        var roleId = RoleIds.For(role);
        return db.UserRoles.CountAsync(ur => ur.RoleId == roleId, cancellationToken);
    }

    // --- helpers ------------------------------------------------------------------------------------------------------

    private sealed class UserRow
    {
        public required ApplicationUser User { get; init; }

        public required string RoleName { get; init; }
    }

    // Member-initialiser projection (not a constructor call) so EF Core can translate filters and ordering over it.
    private IQueryable<UserRow> Query(Guid? onlyUserId = null)
    {
        var source = db.Users.AsNoTracking();
        if (onlyUserId is { } id)
        {
            source = source.Where(u => u.Id == id);
        }

        return from user in source
               join userRole in db.UserRoles on user.Id equals userRole.UserId
               join role in db.Roles on userRole.RoleId equals role.Id
               select new UserRow { User = user, RoleName = role.Name! };
    }

    private UserAccount? Map(UserRow row) =>
        RoleNames.TryParse(row.RoleName, out var role) ? ToAccount(row.User, role) : null;

    private async Task<UserAccount?> ToAccountAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var names = await users.GetRolesAsync(user);

        // A user without a valid role has no access to anything, so it is treated as unknown.
        return names.Count == 1 && RoleNames.TryParse(names[0], out var role) ? ToAccount(user, role) : null;
    }

    private UserAccount ToAccount(ApplicationUser user, Role role) =>
        new(
            user.Id,
            user.Email ?? string.Empty,
            user.DisplayName,
            role,
            user.Department,
            user.Language,
            user.SecurityStamp ?? string.Empty,
            IsLockedOut: user.LockoutEnabled && user.LockoutEnd is { } end && end >= clock.UtcNow);

    private void BurnPasswordTime(string password) =>
        hasher.VerifyHashedPassword(null!, DummyHash, password);

    private static Error MapIdentityErrors(IEnumerable<IdentityError> errors)
    {
        var list = errors.ToList();

        if (list.Any(e => e.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName)))
        {
            return IdentityErrors.EmailTaken;
        }

        var password = list.Where(e => e.Code.StartsWith("Password", StringComparison.Ordinal)).Select(e => e.Description).ToArray();
        var other = list.Where(e => !e.Code.StartsWith("Password", StringComparison.Ordinal)).Select(e => e.Description).ToArray();

        var fields = new Dictionary<string, string[]>();
        if (password.Length > 0)
        {
            fields["Password"] = password;
        }

        if (other.Length > 0)
        {
            fields["User"] = other;
        }

        return Error.Validation("Validation.Failed", "The user could not be created.", fields);
    }
}
