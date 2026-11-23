using DocuMind.Application.Abstractions.Security;

namespace DocuMind.Application.Memories;

/// <summary>One memory as its owner sees it.</summary>
public sealed record MemoryItem(Guid Id, string Text, DateTimeOffset CreatedAt);

/// <summary>The caller's own memories, oldest first. There is no user id here on purpose: the caller is always the signed-in user.</summary>
[RequiresAuthentication]
public sealed record ListMyMemoriesQuery;

/// <summary>
/// Deletes one of the caller's own memories. Somebody else's memory (an Admin's included) and an id that does not exist both answer
/// "not found".
/// </summary>
[RequiresAuthentication]
public sealed record DeleteMyMemoryCommand(Guid MemoryId);
