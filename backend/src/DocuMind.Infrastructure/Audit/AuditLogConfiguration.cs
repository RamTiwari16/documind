using DocuMind.Domain.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocuMind.Infrastructure.Audit;

internal sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("AuditLogs");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Action).HasMaxLength(AuditLog.MaxActionLength).IsRequired();
        builder.Property(a => a.Outcome).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(a => a.ResourceType).HasMaxLength(AuditLog.MaxResourceTypeLength);
        builder.Property(a => a.ResourceId).HasMaxLength(AuditLog.MaxResourceIdLength);
        builder.Property(a => a.CorrelationId).HasMaxLength(AuditLog.MaxCorrelationIdLength);
        builder.Property(a => a.Details).HasMaxLength(AuditLog.MaxDetailsLength);
        builder.Property(a => a.Intent).HasMaxLength(AuditLog.MaxIntentLength);
        builder.Property(a => a.Model).HasMaxLength(AuditLog.MaxModelLength);
        builder.Property(a => a.TemplateVersion).HasMaxLength(AuditLog.MaxTemplateVersionLength);
        builder.Property(a => a.SourcesJson); // a JSON array of document ids: nvarchar(max), never cut
        builder.Property(a => a.GuardrailFlags).HasMaxLength(AuditLog.MaxGuardrailFlagsLength);
        builder.Property(a => a.ToolCallsJson).HasMaxLength(AuditLog.MaxToolCallsJsonLength); // a JSON array of tool names, outcomes, timings and ids

        // The Admin page filters by user, action prefix and date, newest first.
        builder.HasIndex(a => a.OccurredAt);
        builder.HasIndex(a => new { a.UserId, a.OccurredAt });
        builder.HasIndex(a => a.Action);

        // Deliberately NO foreign key to users: an audit row must outlive the user it describes.
    }
}
