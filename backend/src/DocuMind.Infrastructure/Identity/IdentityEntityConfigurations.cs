using DocuMind.Domain.Contracts.Identity;
using DocuMind.Domain.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocuMind.Infrastructure.Identity;

internal sealed class ApplicationUserConfiguration : IEntityTypeConfiguration<ApplicationUser>
{
    public void Configure(EntityTypeBuilder<ApplicationUser> builder)
    {
        builder.Property(u => u.DisplayName).HasMaxLength(ApplicationUser.MaxDisplayNameLength).IsRequired();
        builder.Property(u => u.Department).HasMaxLength(ApplicationUser.MaxDepartmentLength).IsRequired();
        builder.Property(u => u.Language).HasMaxLength(ApplicationUser.LanguageLength).IsRequired();
    }
}

/// <summary>The three roles exist from the first migration; the application never creates roles at runtime.</summary>
internal sealed class RoleSeedConfiguration : IEntityTypeConfiguration<IdentityRole<Guid>>
{
    public void Configure(EntityTypeBuilder<IdentityRole<Guid>> builder)
    {
        builder.HasData(Seed(Role.Admin), Seed(Role.Manager), Seed(Role.Viewer));
    }

    private static IdentityRole<Guid> Seed(Role role)
    {
        var name = RoleNames.ToName(role);
        return new IdentityRole<Guid>
        {
            Id = RoleIds.For(role),
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            ConcurrencyStamp = RoleIds.For(role).ToString(), // fixed, so the seed row never shows up as a model change
        };
    }
}

internal sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshTokens");
        builder.HasKey(t => t.Id);

        builder.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
        builder.HasIndex(t => t.TokenHash).IsUnique();
        builder.HasIndex(t => t.FamilyId);
        builder.HasIndex(t => t.UserId);

        // Two parallel rotations of one token: the second SaveChanges fails instead of minting a second successor.
        builder.Property(t => t.RowVersion).IsRowVersion();

        // Same module, so a real foreign key: deleting a user removes their sessions.
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
