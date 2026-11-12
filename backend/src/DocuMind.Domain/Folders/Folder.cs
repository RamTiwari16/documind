using DocuMind.Domain.Common;

namespace DocuMind.Domain.Folders;

public sealed class Folder
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;

    private Folder()
    {
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = string.Empty;

    public string Description { get; private set; } = string.Empty;

    public Guid CreatedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static Result<Folder> Create(string? name, string? description, Guid createdBy, DateTimeOffset now)
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        var trimmedDescription = description?.Trim() ?? string.Empty;

        if (trimmedName.Length == 0)
        {
            return Result.Failure<Folder>(Error.Validation("Folder.NameRequired", "A folder needs a name."));
        }

        if (trimmedName.Length > MaxNameLength)
        {
            return Result.Failure<Folder>(
                Error.Validation("Folder.NameTooLong", $"A folder name can have at most {MaxNameLength} characters."));
        }

        if (trimmedDescription.Length > MaxDescriptionLength)
        {
            return Result.Failure<Folder>(
                Error.Validation("Folder.DescriptionTooLong", $"A description can have at most {MaxDescriptionLength} characters."));
        }

        return new Folder
        {
            Id = Guid.NewGuid(),
            Name = trimmedName,
            Description = trimmedDescription,
            CreatedBy = createdBy,
            CreatedAt = now,
        };
    }
}
