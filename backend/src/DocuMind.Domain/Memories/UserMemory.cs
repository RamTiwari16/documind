using DocuMind.Domain.Common;

namespace DocuMind.Domain.Memories;

public static class MemoryErrors
{
    /// <summary>For a memory that does not exist and for one that belongs to somebody else alike (no existence oracle; Admin included).</summary>
    public static readonly Error NotFound = Error.NotFound("Memory.NotFound", "The memory was not found.");

    public static readonly Error Blank = Error.Validation("Memory.Blank", "A memory cannot be empty.");

    public static readonly Error TooLong =
        Error.Validation("Memory.TooLong", $"A memory can have at most {MemoryRules.MaxLength} characters.");

    /// <summary>The text looks like an e-mail address, a phone, Aadhaar or PAN number. The text itself is never repeated in the error.</summary>
    public static readonly Error ContainsPii = Error.Validation("Memory.ContainsPii", "A memory cannot hold personal data such as an e-mail address or an identity number.");
}

/// <summary>
/// One thing the assistant was asked to remember about a user ("I prefer short answers"). It belongs to exactly one user and nobody
/// else, an Admin included, can read or delete it. It is created only by the chat, when the user explicitly asks for it.
/// </summary>
public sealed class UserMemory
{
    private UserMemory()
    {
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public string Text { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The text is trimmed first. A blank text, one over <see cref="MemoryRules.MaxLength"/> and one with personal data are refused.</summary>
    public static Result<UserMemory> Create(Guid userId, string? text, DateTimeOffset now)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return Result.Failure<UserMemory>(MemoryErrors.Blank);
        }

        if (trimmed.Length > MemoryRules.MaxLength)
        {
            return Result.Failure<UserMemory>(MemoryErrors.TooLong);
        }

        if (MemoryRules.ContainsPii(trimmed))
        {
            return Result.Failure<UserMemory>(MemoryErrors.ContainsPii);
        }

        return new UserMemory { Id = Guid.NewGuid(), UserId = userId, Text = trimmed, CreatedAt = now };
    }
}
