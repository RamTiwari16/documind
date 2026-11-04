using DocuMind.Domain.Folders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocuMind.Infrastructure.Folders;

internal sealed class FolderConfiguration : IEntityTypeConfiguration<Folder>
{
    public void Configure(EntityTypeBuilder<Folder> builder)
    {
        builder.ToTable("Folders");
        builder.HasKey(f => f.Id);

        builder.Property(f => f.Name).HasMaxLength(Folder.MaxNameLength).IsRequired();
        builder.Property(f => f.Description).HasMaxLength(Folder.MaxDescriptionLength).IsRequired();

        // The column collation is case-insensitive (SQL Server default), so this also forbids "hr" next to "HR".
        builder.HasIndex(f => f.Name).IsUnique();
    }
}

internal sealed class FolderGrantConfiguration : IEntityTypeConfiguration<FolderGrant>
{
    public void Configure(EntityTypeBuilder<FolderGrant> builder)
    {
        builder.ToTable("FolderPermissions");

        // Spec 4.6: unique on (FolderId, UserId). Using it as the key means no second row can ever exist.
        builder.HasKey(g => new { g.FolderId, g.UserId });

        builder.Property(g => g.Access).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.HasIndex(g => g.UserId);

        builder.HasOne<Folder>().WithMany().HasForeignKey(g => g.FolderId).OnDelete(DeleteBehavior.Cascade);

        // Deliberately NO foreign key to the Identity user table: modules never join each other's tables (spec 4.2).
    }
}
