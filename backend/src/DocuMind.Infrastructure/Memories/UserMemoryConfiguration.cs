using DocuMind.Domain.Memories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocuMind.Infrastructure.Memories;

internal sealed class UserMemoryConfiguration : IEntityTypeConfiguration<UserMemory>
{
    public void Configure(EntityTypeBuilder<UserMemory> builder)
    {
        builder.ToTable("UserMemories");
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Text).HasMaxLength(MemoryRules.MaxLength).IsRequired();

        // "My memories, oldest first" and "how many do I have": one seek per user.
        builder.HasIndex(m => new { m.UserId, m.CreatedAt });

        // Deliberately NO foreign key to the Identity user table: modules never join each other's tables (spec 4.2). Users cannot be
        // deleted today; when they can, their memories are purged by the Memories module, not by a cascade across modules.
    }
}
