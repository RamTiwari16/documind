using DocuMind.Application.Abstractions;
using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Folders;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>
/// Creates the three demo users and two demo folders so a fresh install can be tried at once, and so later milestones
/// have a permission fixture (a Viewer who cannot see "Internal Policies"). Idempotent: existing rows are never touched,
/// in particular an existing user's password is never reset.
/// </summary>
public sealed partial class DemoDataSeeder(
    AppDbContext db,
    UserManager<ApplicationUser> users,
    IClock clock,
    IOptions<SeedOptions> options,
    ILogger<DemoDataSeeder> logger)
{
    public const string AdminEmail = "admin@documind.local";
    public const string ManagerEmail = "manager@documind.local";
    public const string ViewerEmail = "viewer@documind.local";
    public const string CircularsFolder = "Public Circulars";
    public const string PoliciesFolder = "Internal Policies";

    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        var seed = options.Value;

        var admin = await EnsureUserAsync(AdminEmail, "Asha Admin", Role.Admin, "Administration", "en", seed.AdminPassword);
        var manager = await EnsureUserAsync(ManagerEmail, "Manoj Manager", Role.Manager, "Compliance", "en", seed.ManagerPassword);
        var viewer = await EnsureUserAsync(ViewerEmail, "Vidya Viewer", Role.Viewer, "Operations", "hi", seed.ViewerPassword);

        // Folders need an owner, so they only appear when the admin exists (seeded now or earlier).
        var owner = admin ?? (await users.FindByEmailAsync(AdminEmail))?.Id;
        if (owner is null)
        {
            return;
        }

        var circulars = await EnsureFolderAsync(CircularsFolder, "Public RBI circulars and notifications.", owner.Value, cancellationToken);
        var policies = await EnsureFolderAsync(PoliciesFolder, "Internal policies. Managers may read them; Viewers have no access.", owner.Value, cancellationToken);

        await EnsureGrantAsync(circulars, manager, FolderAccessLevel.Write, cancellationToken);
        await EnsureGrantAsync(circulars, viewer, FolderAccessLevel.Read, cancellationToken);
        await EnsureGrantAsync(policies, manager, FolderAccessLevel.Read, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<Guid?> EnsureUserAsync(string email, string displayName, Role role, string department, string language, string? password)
    {
        var existing = await users.FindByEmailAsync(email);
        if (existing is not null)
        {
            return existing.Id;
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            LogUserSkipped(role);
            return null;
        }

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            Email = email,
            DisplayName = displayName,
            Department = department,
            Language = language,
            CreatedAt = clock.UtcNow,
        };

        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded)
        {
            // Codes only (for example PasswordTooShort): the password itself must never reach a log or an exception.
            throw new InvalidOperationException(
                $"The seed password for the {role} demo user was rejected: {string.Join(", ", created.Errors.Select(e => e.Code))}. " +
                "Passwords need 12+ characters with an upper-case letter, a lower-case letter and a digit.");
        }

        var roleAdded = await users.AddToRoleAsync(user, RoleNames.ToName(role));
        if (!roleAdded.Succeeded)
        {
            throw new InvalidOperationException($"The {role} demo user could not be given its role.");
        }

        LogUserCreated(role);
        return user.Id;
    }

    private async Task<Guid> EnsureFolderAsync(string name, string description, Guid owner, CancellationToken cancellationToken)
    {
        var existing = await db.Folders.AsNoTracking().Where(f => f.Name == name).Select(f => (Guid?)f.Id).FirstOrDefaultAsync(cancellationToken);
        if (existing is { } id)
        {
            return id;
        }

        var folder = Folder.Create(name, description, owner, clock.UtcNow).Value;
        db.Folders.Add(folder);
        await db.SaveChangesAsync(cancellationToken);
        LogFolderCreated(name);
        return folder.Id;
    }

    private async Task EnsureGrantAsync(Guid folderId, Guid? userId, FolderAccessLevel level, CancellationToken cancellationToken)
    {
        if (userId is not { } user)
        {
            return;
        }

        var exists = await db.FolderPermissions.AnyAsync(g => g.FolderId == folderId && g.UserId == user, cancellationToken);
        if (!exists)
        {
            db.FolderPermissions.Add(FolderGrant.Grant(folderId, user, level));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo user {Role} not created: no seed password is configured.")]
    private partial void LogUserSkipped(Role role);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo user {Role} created.")]
    private partial void LogUserCreated(Role role);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo folder {Folder} created.")]
    private partial void LogFolderCreated(string folder);
}
