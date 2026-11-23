using DocuMind.Domain.Common;

namespace DocuMind.Domain.Chats;

public static class ChatErrors
{
    /// <summary>For a chat that does not exist and for one that belongs to somebody else alike (no existence oracle; Admin included).</summary>
    public static readonly Error NotFound = Error.NotFound("Chat.NotFound", "The chat was not found.");

    /// <summary>The user already has the most chats they may keep (<c>Chats:MaxPerUser</c>). Nothing is deleted for them: they choose what to delete.</summary>
    public static readonly Error LimitReached =
        Error.Conflict("Chat.LimitReached", "You have reached the maximum number of chats. Delete a chat you no longer need to start a new one.");

    /// <summary>The AI service could not be reached or answered with a failure before a single byte of the answer was streamed.</summary>
    public static readonly Error AiUnavailable =
        Error.BadGateway("Chat.AiUnavailable", "The answer service is not available right now. Please try again in a moment.");
}

/// <summary>One conversation. It belongs to exactly one user and nobody else (not even an Admin) can read it.</summary>
public sealed class Chat
{
    public const int MaxTitleLength = 200;

    /// <summary>The title of a chat that nobody named: it is replaced by the first question.</summary>
    public const string DefaultTitle = "New chat";

    /// <summary>The longest title made from a question (one line).</summary>
    public const int MaxAutoTitleLength = 60;

    private Chat()
    {
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public string Title { get; private set; } = DefaultTitle;

    /// <summary>The longest summary of the older part of a conversation that a chat keeps (the AI service's contract says the same).</summary>
    public const int MaxSummaryLength = 4000;

    /// <summary>
    /// The summary of the older part of the conversation (M5). It covers the oldest <see cref="SummarizedMessageCount"/> messages of
    /// the chat; null until the chat has grown long enough to need one.
    /// </summary>
    public string? HistorySummary { get; private set; }

    /// <summary>
    /// How many of the chat's oldest messages (ordered by <c>CreatedAt</c>, then <c>Id</c>) <see cref="HistorySummary"/> stands for.
    /// The next request to the AI service sends the summary and only the messages after these.
    /// </summary>
    public int SummarizedMessageCount { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <param name="title">What the user called it. Blank means <see cref="DefaultTitle"/>.</param>
    public static Chat Create(Guid userId, string? title, DateTimeOffset now)
    {
        var line = SingleLine(title);
        return new Chat
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Title = line.Length == 0 ? DefaultTitle : Truncate(line, MaxTitleLength),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>A chat with the default title takes its title from the first question. A chat somebody named keeps its name.</summary>
    public void NameAfterFirstQuestion(string question)
    {
        if (Title != DefaultTitle)
        {
            return;
        }

        var line = SingleLine(question);
        if (line.Length > 0)
        {
            Title = Truncate(line, MaxAutoTitleLength);
        }
    }

    public void Touch(DateTimeOffset now) => UpdatedAt = now;

    /// <summary>
    /// Replaces the summary with a newer one that also covers the next <paramref name="coversMessages"/> messages. A blank text or one
    /// over <see cref="MaxSummaryLength"/> is ignored and changes nothing; the count of covered messages never goes down.
    /// </summary>
    /// <param name="text">The new summary. It was built from the previous summary and the messages after it, so it replaces the old one.</param>
    /// <param name="coversMessages">How many messages after the ones already covered it stands for. Negative counts as none.</param>
    public void ApplySummary(string? text, int coversMessages, DateTimeOffset now)
    {
        var summary = text?.Trim();
        if (string.IsNullOrEmpty(summary) || summary.Length > MaxSummaryLength)
        {
            return;
        }

        HistorySummary = summary;
        SummarizedMessageCount = (int)Math.Min((long)SummarizedMessageCount + Math.Max(0, coversMessages), int.MaxValue);
        UpdatedAt = now;
    }

    /// <summary>Control characters and runs of white space become one space: a title is one line, whatever the question was.</summary>
    private static string SingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>Cuts at <paramref name="max"/> characters, with an ellipsis inside the limit, never in the middle of a surrogate pair.</summary>
    private static string Truncate(string line, int max)
    {
        if (line.Length <= max)
        {
            return line;
        }

        var cut = max - 1;
        if (char.IsHighSurrogate(line[cut - 1]))
        {
            cut--;
        }

        return line[..cut].TrimEnd() + "…";
    }
}
