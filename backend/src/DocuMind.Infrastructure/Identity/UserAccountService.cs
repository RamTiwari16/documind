using DocuMind.Application.Abstractions;
using DocuMind.Application.Identity;
using DocuMind.Domain.Common;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Identity;

/// <summary>
/// ASP.NET Core Identity behind the Application port. User and role storage go through <see cref="UserManager{TUser}"/>;
/// nothing here stores or logs a password. Passwords are verified with <see cref="IPasswordHasher{TUser}"/> directly and
/// failed-attempt counting is NOT left to Identity (see CheckCredentialsAsync).
/// </summary>
public sealed class UserAccountService(
    UserManager<ApplicationUser> users,
    AppDbContext db,
    IClock clock,
    IPasswordHasher<ApplicationUser> hasher,
    LoginAttemptGate gate,
    IOptions<AuthOptions> authOptions,
    DummyPasswordHash dummyHash) : IUserAccountService
{
    // How long one attempt waits for its turn behind other attempts on the SAME account before it is refused without acting.
    private TimeSpan GateWait => authOptions.Value.LoginQueueWait;

    /// <summary>
    /// Every attempt spends the same expensive work (one password hash) and a similar amount of database work, then only the
    /// cheap bookkeeping takes turns. The paths are NOT identical (a locked account runs 3 statements and writes nothing, an
    /// unknown email 5, an open account 5 with a correct password or 6 with a wrong one, plus its turn), which leaves a measured
    /// residual of about 10 to 16 ms for a simultaneous pair on an idle machine (more under CPU contention) and a few milliseconds
    /// sequentially; that residual is accepted (ADR-002). The order matters for what an observer can learn:
    /// <list type="number">
    /// <item>A locked account is refused at once, without queueing (a dummy hash is burned so it costs what a real check does).</item>
    /// <item>The password hash is verified OUTSIDE the gate, so simultaneous attempts hash in parallel exactly like attempts on an
    /// unknown email or a locked account do: the three cases differ only by the accepted residual above, not by a whole hash.</item>
    /// <item>Then the attempt takes its turn on the account (<see cref="LoginAttemptGate"/>, a few milliseconds), RE-READS the lock,
    /// and only if the account is still open acts on the hash result: a success resets the counter, a failure is counted by ONE
    /// atomic statement that becomes the lock-out the moment the count reaches five. If the lock was set meanwhile, the result is
    /// discarded and the attempt is refused as locked even when the password was right.</item>
    /// </list>
    /// So the fifth failure sets the lock before the sixth attempt can act: at most five guesses ever get an answer per lock cycle
    /// in this API process however many requests arrive together (with several instances the budget can exceed five by at most the
    /// number of instances, ADR-002), and the others hash but their outcome is never used or revealed.
    /// Identity's own counter (read user, check, AccessFailedAsync) lost its concurrency races: 30 parallel guesses gave 24 server
    /// errors and a lock-out after about 80 guesses. Claiming a slot BEFORE checking let overlapping correct logins and cancelled
    /// requests lock the real owner; holding the gate DURING the hash made a pair of simultaneous wrong guesses visibly slower
    /// (about 155 ms against 82 ms) than the same pair against an unknown or locked account. Nothing is reserved in advance now, so
    /// a refused attempt never starts a lock-out and an aborted request leaves nothing behind. Once the attempt has read the lock
    /// at its turn, the bookkeeping that follows ignores the request's cancellation token on purpose: the guess has been acted on,
    /// so it must be counted (or the counter reset). The wait for the turn and that first read DO honour the token: an attempt
    /// aborted there is hashed but never counted, and nothing was revealed to anybody.
    /// The password is verified with the hasher directly, not with UserManager.CheckPasswordAsync: that method rewrites the whole
    /// tracked user row (and rotates the security stamp) when a hash needs upgrading, and outside the gate that stale row could
    /// erase a lock set meanwhile. An upgrade is done here instead, AFTER the turn and only for an attempt that was acted on
    /// (open account, right password: its 200 is visible anyway, so the extra hash reveals nothing), as a conditional write of
    /// the hash and the concurrency stamp only (never the security stamp, so no session ends). Every write to the counter, the lock or the hash also replaces the ConcurrencyStamp, so a stale
    /// UserManager write elsewhere (a role change) fails with a concurrency error instead of silently erasing them.
    /// </summary>
    public async Task<CredentialCheck> CheckCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        var user = await users.FindByEmailAsync(email);
        var account = user is null ? null : await ToAccountAsync(user, cancellationToken);

        if (user is null || account is null)
        {
            if (user is not null)
            {
                Detach(user);
            }

            await DecoyAttemptAsync(cancellationToken);
            BurnPasswordTime(password);
            return new CredentialCheck(CredentialStatus.InvalidCredentials, null);
        }

        var userId = user.Id;

        // Cheap first look: a locked account is refused without queueing behind anybody and without a real check.
        if (await IsLockedAsync(userId, clock.UtcNow, cancellationToken))
        {
            Detach(user);
            BurnPasswordTime(password);
            return new CredentialCheck(CredentialStatus.LockedOut, account with { IsLockedOut = true });
        }

        // The expensive part runs outside the gate, in parallel with other attempts (see the summary above).
        var storedHash = user.PasswordHash;
        var verdict = storedHash is null ? FailWithoutHash(password) : hasher.VerifyHashedPassword(user, storedHash, password);
        var passwordOk = verdict != PasswordVerificationResult.Failed;

        var locked = false;
        var lockoutStarted = false;

        using (var turn = await gate.EnterAsync(userId, GateWait, cancellationToken))
        {
            if (turn is null)
            {
                Detach(user);
                return new CredentialCheck(CredentialStatus.Busy, account); // waited too long for a turn: refused, result unused
            }

            var now = clock.UtcNow;
            locked = await IsLockedAsync(userId, now, cancellationToken); // may have been set while this attempt was hashing

            if (!locked)
            {
                if (passwordOk)
                {
                    var stamp = NewConcurrencyStamp();
                    await db.Users.Where(u => u.Id == userId)
                        .ExecuteUpdateAsync(
                            s => s.SetProperty(u => u.AccessFailedCount, 0).SetProperty(u => u.ConcurrencyStamp, stamp),
                            CancellationToken.None);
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
            return new CredentialCheck(CredentialStatus.LockedOut, account with { IsLockedOut = true }); // result discarded
        }

        if (passwordOk)
        {
            if (verdict == PasswordVerificationResult.SuccessRehashNeeded)
            {
                await UpgradeHashAsync(user, userId, storedHash!, password);
            }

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
                return Result.Failure(RoleChangeErrors.From(removed, "The role could not be changed."));
            }
        }

        var added = await users.AddToRoleAsync(user, RoleNames.ToName(role));
        if (!added.Succeeded)
        {
            return Result.Failure(RoleChangeErrors.From(added, "The role could not be changed."));
        }

        // New stamp: every access token issued under the old role is rejected from now on.
        var stamped = await users.UpdateSecurityStampAsync(user);
        return stamped.Succeeded
            ? Result.Success()
            : Result.Failure(RoleChangeErrors.From(stamped, "The sessions could not be ended."));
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
        await CountFailureAsync(userId, now, CancellationToken.None);
        return await IsLockedAsync(userId, now, CancellationToken.None);
    }

    // The ONE statement that counts a failure; the decoy for unknown emails runs exactly the same text against nobody, so the two
    // cannot drift apart and reintroduce a timing difference.
    private async Task CountFailureAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const int max = IdentityPolicy.MaxFailedAccessAttempts;
        DateTimeOffset? until = now + IdentityPolicy.LockoutDuration;
        var stamp = NewConcurrencyStamp();

        await db.Users
            .Where(u => u.Id == userId && u.LockoutEnabled)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(u => u.LockoutEnd, u => u.AccessFailedCount + 1 >= max ? until : u.LockoutEnd)
                    .SetProperty(u => u.AccessFailedCount, u => u.AccessFailedCount + 1 >= max ? 0 : u.AccessFailedCount + 1)
                    .SetProperty(u => u.ConcurrencyStamp, stamp),
                cancellationToken);
    }

    /// <summary>A stored hash made with weaker settings than today's is replaced by a fresh one: the hash and the concurrency stamp, only if nobody changed the password meanwhile.</summary>
    private async Task UpgradeHashAsync(ApplicationUser user, Guid userId, string oldHash, string password)
    {
        var fresh = hasher.HashPassword(user, password);
        var stamp = NewConcurrencyStamp();
        await db.Users.Where(u => u.Id == userId && u.PasswordHash == oldHash)
            .ExecuteUpdateAsync(
                s => s.SetProperty(u => u.PasswordHash, fresh).SetProperty(u => u.ConcurrencyStamp, stamp),
                CancellationToken.None);
    }

    private static string NewConcurrencyStamp() => Guid.NewGuid().ToString();

    /// <summary>The same reads and writes a real attempt does, against nobody, so an unknown email costs what a known one does.</summary>
    private async Task DecoyAttemptAsync(CancellationToken cancellationToken)
    {
        var nobody = Guid.NewGuid();
        var now = clock.UtcNow;

        _ = await db.UserRoles.CountAsync(ur => ur.UserId == nobody, cancellationToken);
        _ = await IsLockedAsync(nobody, now, cancellationToken);
        await CountFailureAsync(nobody, now, cancellationToken);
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

    // Verified against when the email is unknown or the attempt is refused, so every login spends about the same time hashing
    // and "does this email exist?" cannot be read from response timing. The dummy is made by the registered hasher (same cost).
    private void BurnPasswordTime(string password) =>
        hasher.VerifyHashedPassword(null!, dummyHash.Value, password);

    // A user without a stored hash can never sign in with a password, but still costs one hash so it cannot be told apart.
    private PasswordVerificationResult FailWithoutHash(string password)
    {
        BurnPasswordTime(password);
        return PasswordVerificationResult.Failed;
    }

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
