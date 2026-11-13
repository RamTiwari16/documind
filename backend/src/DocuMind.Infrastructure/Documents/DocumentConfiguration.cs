using DocuMind.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocuMind.Infrastructure.Documents;

internal sealed class DocumentConfiguration : IEntityTypeConfiguration<Document>
{
    public void Configure(EntityTypeBuilder<Document> builder)
    {
        builder.ToTable("Documents");
        builder.HasKey(d => d.Id);

        builder.Property(d => d.FileName).HasMaxLength(Document.MaxFileNameLength).IsRequired();
        builder.Property(d => d.StoragePath).HasMaxLength(Document.MaxStoragePathLength).IsRequired();
        builder.Property(d => d.ContentHash).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(d => d.ErrorCode).HasMaxLength(Document.MaxErrorCodeLength);

        // A result from the worker and a "reprocess" from a person can reach the same row at the same moment: the second writer
        // must lose visibly (a concurrency exception: the API answers 409, the status consumer retries) and never overwrite silently.
        builder.Property<byte[]>("RowVersion").IsRowVersion();

        // The folder listing (newest first) and the stuck-document sweeper (by status and age).
        builder.HasIndex(d => new { d.FolderId, d.CreatedAt });
        builder.HasIndex(d => new { d.Status, d.UpdatedAt });

        // Deliberately no foreign key to Folders: modules do not join each other's tables (spec 4.2). Access is checked through
        // the Folders contract, and no folder can be deleted yet.
    }
}
