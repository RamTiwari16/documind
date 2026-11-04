using DocuMind.Application.Abstractions;
using DocuMind.Application.Identity;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// ASP.NET Core Identity behind the Application port. Passwords and role storage go through <see cref="UserManager{TUser}"/>;
/// nothing here stores or logs a password. Failed-attempt counting is NOT left to Identity (see CheckCredentialsAsync).
/// </summary>
public sealed class UserAccountService(
    UserManager<ApplicationUser> users,
    AppDbContext db,
    IClock clock,
    IPasswordHasher<ApplicationUser> hasher,
    LoginAttemptGate gate) : IUserAccountService
{
    // How long one attempt waits for its turn behind other attempts on the SAME account before it is refused unchecked.
    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(10);

    // Verified against when the email is unknown or the attempt is refused, so every login spends about the same time
    // hashing and "does this email exist?" cannot be read from response timing.
    private static readonly string DummyHash = new PasswordHasher<ApplicationUser>().HashPassword(null!, "documind-timing-equaliser-1A");

    /// <summary>
    /// Password checks for one account run ONE AT A TIME (<see cref="LoginAttemptGate"/>), and each failure is counted with a single
    /// atomic statement that turns into the lock-out the moment the count reaches five. So the fifth failure sets the lock before the
    /// sixth guess can start: at most five guesses are ever evaluated per cycle however many requests arrive together.
    /// Identity's own counter (read user, check, AccessFailedAsync) lost its concurrency races: 30 parallel guesses gave 24 server
    /// errors and a lock-out after about 80 guesses. An earlier version of this method claimed a slot BEFORE checking, which let
    /// overlapping correct logins and cancelled requests lock the real owner; nothing is reserved in advance now, so a refused
    /// attempt never starts a lock-out and an aborted request leaves nothing behind. Bookkeeping after the check ignores the
    /// request's cancellation token on purpose: the guess has been evaluated, so it must be counted (or the counter reset).
    /// </summary>
    public async Task<CredentialCheck> CheckCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        var user = await users.FindByEmailAsync(email);
        var account = user is null ? null : await ToAccountAsync(user, cancellationToken);

        if (user is null || account is null)
        {
            await DecoyAttemptAsync(cancellationToken);
            BurnPasswordTime(password);
            return new CredentialCheck(CredentialStatus.InvalidCredentials, null);
        }

        var userId = user.Id;
        var locked = false;
        var passwordOk = false;
        var lockoutStarted = false;

        using (var turn = await gate.EnterAsync(userId, GateWait, cancellationToken))
        {
            if (turn is null)
            {
                Detach(user);
                return new CredentialCheck(CredentialStatus.InvalidCredentials, account); // too many queued attempts: refused unchecked
            }

            var now = clock.UtcNow;
            locked = await IsLockedAsync(userId, now, cancellationToken);

            if (!locked)
            {
                passwordOk = await users.CheckPasswordAsync(user, password);

                if (passwordOk)
                {
                    await db.Users.Where(u => u.Id == userId)
                        .ExecuteUpdateAsync(s => s.SetProperty(u => u.AccessFailedCount, 0), CancellationToken.None);
                }
                else
                {
                    lockoutStarted = await RecordFailureAsync(userId, now);
                }
            }
        }

        Detach(user); // never let a stale copy of the user ride along with the audit row's SaveChanges

        if (locked)
        {
            BurnPasswordTime(password); // outside the gate: refused attempts must not queue behind each other
            return new CredentialCheck(CredentialStatus.LockedOut, account with { IsLockedOut = true });
        }

        if (passwordOk)
        {
            return new CredentialCheck(CredentialStatus.Succeeded, account);
        }

        return lockoutStarted
            ? new CredentialCheck(CredentialStatus.LockedOut, account with { IsLockedOut = true }, LockoutStarted: true)
            : new CredentialCheck(CredentialStatus.InvalidCredentials, account);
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

    // --- login attempt accounting ------------------------------------------------------------------------------------

    private async Task<bool> IsLockedAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var state = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.LockoutEnabled, u.LockoutEnd })
            .SingleOrDefaultAsync(cancellationToken);

        return state is { LockoutEnabled: true, LockoutEnd: { } end } && end >= now;
    }

    /// <summary>
    /// One atomic statement: count the failure and, if that was the fifth, set the lock and reset the counter. All right-hand
    /// sides read the row's OLD values, so the lock decision and the count cannot disagree. True when this failure started the lock.
    /// </summary>
    private async Task<bool> RecordFailureAsync(Guid userId, DateTimeOffset now)
    {
        const int max = IdentityPolicy.MaxFailedAccessAttempts;
        DateTimeOffset? until = now + IdentityPolicy.LockoutDuration;

        await db.Users
            .Where(u => u.Id == userId && u.LockoutEnabled)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(u => u.LockoutEnd, u => u.AccessFailedCount + 1 >= max ? until : u.LockoutEnd)
                    .SetProperty(u => u.AccessFailedCount, u => u.AccessFailedCount + 1 >= max ? 0 : u.AccessFailedCount + 1),
                CancellationToken.None);

        return await IsLockedAsync(userId, now, CancellationToken.None);
    }

    /// <summary>The same reads and writes a real attempt does, against nobody, so an unknown email costs what a known one does.</summary>
    private async Task DecoyAttemptAsync(CancellationToken cancellationToken)
    {
        var nobody = Guid.NewGuid();
        var now = clock.UtcNow;
        const int max = IdentityPolicy.MaxFailedAccessAttempts;
        DateTimeOffset? until = now + IdentityPolicy.LockoutDuration;

        _ = await db.UserRoles.CountAsync(ur => ur.UserId == nobody, cancellationToken);
        _ = await IsLockedAsync(nobody, now, cancellationToken);
        await db.Users
            .Where(u => u.Id == nobody && u.LockoutEnabled)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(u => u.LockoutEnd, u => u.AccessFailedCount + 1 >= max ? until : u.LockoutEnd)
                    .SetProperty(u => u.AccessFailedCount, u => u.AccessFailedCount + 1 >= max ? 0 : u.AccessFailedCount + 1),
                cancellationToken);
        _ = await IsLockedAsync(nobody, now, cancellationToken);
    }

    private void Detach(ApplicationUser user) => db.Entry(user).State = EntityState.Detached;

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
