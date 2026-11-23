using DocuMind.Domain.Chats;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DocuMind.Infrastructure.Chats;

internal sealed class ChatConfiguration : IEntityTypeConfiguration<Chat>
{
    public void Configure(EntityTypeBuilder<Chat> builder)
    {
        builder.ToTable("Chats");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Title).HasMaxLength(Chat.MaxTitleLength).IsRequired();
        builder.Property(c => c.HistorySummary); // nvarchar(max), at most Chat.MaxSummaryLength characters (the domain enforces it)

        // How many of the oldest messages the summary covers. Chats made before M5 start at 0: nothing summarised.
        builder.Property(c => c.SummarizedMessageCount).HasDefaultValue(0).IsRequired();

        // "My chats, most recently active first": one seek per user.
        builder.HasIndex(c => new { c.UserId, c.UpdatedAt });

        // Deliberately NO foreign key to the Identity user table: modules never join each other's tables (spec 4.2).
    }
}

internal sealed class ChatMessageConfiguration : IEntityTypeConfiguration<ChatMessage>
{
    public void Configure(EntityTypeBuilder<ChatMessage> builder)
    {
        builder.ToTable("ChatMessages");
        builder.HasKey(m => m.Id);

        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(m => m.Content).IsRequired(); // nvarchar(max)
        builder.Property(m => m.CitationsJson);
        builder.Property(m => m.Intent).HasMaxLength(ChatMessage.MaxIntentLength);
        builder.Property(m => m.Model).HasMaxLength(ChatMessage.MaxModelLength);
        builder.Property(m => m.TemplateVersion).HasMaxLength(ChatMessage.MaxTemplateVersionLength);

        // A chat's messages in order, and "the last six": one seek per chat.
        builder.HasIndex(m => new { m.ChatId, m.CreatedAt });

        // The messages of a chat go with the chat.
        builder.HasOne<Chat>().WithMany().HasForeignKey(m => m.ChatId).OnDelete(DeleteBehavior.Cascade);
    }
}
