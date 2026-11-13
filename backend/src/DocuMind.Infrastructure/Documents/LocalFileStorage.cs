using System.Buffers;
using System.Security.Cryptography;
using DocuMind.Application.Documents;
using DocuMind.Domain.Common;
using DocuMind.Domain.Documents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure.Documents;

/// <summary>
/// Uploads on a local (shared) volume. A file is written to a temporary name while its size is counted and its SHA-256 computed,
/// then moved to <c>{folder}/{random}.pdf</c> in one step, so no half-written file ever has a final name. The name is random and
/// the user's own file name never gets here, so there is no path to traverse. Logs name storage paths (random) only.
/// </summary>
public sealed partial class LocalFileStorage : IFileStorage
{
    private const int BufferSize = 81920;
    private const string IncomingDirectory = ".incoming";

    private readonly string _root;
    private readonly ILogger<LocalFileStorage> _logger;

    public LocalFileStorage(IOptions<StorageOptions> options, ILogger<LocalFileStorage> logger)
    {
        // No trailing separator: with "/data/files/" every path would look like it is outside the root and every delete refused.
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Value.RootPath));
        _logger = logger;
    }

    public async Task<Result<StoredFile>> SaveAsync(
        Guid folderId, ReadOnlyMemory<byte> header, Stream rest, long maxBytes, CancellationToken cancellationToken)
    {
        var incoming = Path.Combine(_root, IncomingDirectory);
        CreateDirectory(incoming);
        var temporary = Path.Combine(incoming, $"{Guid.NewGuid():N}.part");

        try
        {
            var written = await CopyAsync(temporary, header, rest, maxBytes, cancellationToken);
            if (written is null)
            {
                File.Delete(temporary);
                return Result.Failure<StoredFile>(DocumentErrors.TooLarge(maxBytes));
            }

            var folderDirectory = folderId.ToString("N");
            var relative = $"{folderDirectory}/{Guid.NewGuid():N}.pdf";
            var target = Path.Combine(_root, folderDirectory, Path.GetFileName(relative));
            CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(temporary, target);
            ShareReadOnly(target);

            return new StoredFile(relative, written.Value.Size, Convert.ToHexString(written.Value.Hash).ToLowerInvariant());
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    public Task DeleteAsync(string storagePath, CancellationToken cancellationToken)
    {
        try
        {
            var path = ResolveInsideRoot(storagePath);
            if (path is null)
            {
                LogRefused(_logger);
            }
            else
            {
                File.Delete(path); // a file that is already gone is not an error
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogDeleteFailed(_logger, storagePath, exception.GetType().Name);
        }

        return Task.CompletedTask;
    }

    /// <summary>The size and hash of what was written, or null when more than <paramref name="maxBytes"/> arrived.</summary>
    private static async Task<(long Size, byte[] Hash)?> CopyAsync(
        string path, ReadOnlyMemory<byte> header, Stream rest, long maxBytes, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = header.Length;
        if (total > maxBytes)
        {
            return null;
        }

        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await file.WriteAsync(header, cancellationToken);
        hash.AppendData(header.Span);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = await rest.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    return null;
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                hash.AppendData(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        await file.FlushAsync(cancellationToken);
        return (total, hash.GetHashAndReset());
    }

    /// <summary>The full path, or null when <paramref name="storagePath"/> is absolute or leaves the root.</summary>
    private string? ResolveInsideRoot(string storagePath)
    {
        if (string.IsNullOrWhiteSpace(storagePath) || Path.IsPathRooted(storagePath))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(_root, storagePath));
        return full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    /// <summary>
    /// The worker runs as another user and reads this volume: files must be readable by others (0644, folders 0755) whatever the
    /// umask of the API container is.
    /// </summary>
    private static void ShareReadOnly(string file)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    private static void CreateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            const UnixFileMode Shared =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
                UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

            // mkdir applies the process umask to the mode it is given, so set the mode again afterwards: the worker (another
            // user) must be able to enter the folder whatever the umask of this container is.
            Directory.CreateDirectory(directory, Shared);
            File.SetUnixFileMode(directory, Shared);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // best effort: the temporary file lives in .incoming and is harmless
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A stored file could not be removed ({StoragePath}): {Reason}")]
    private static partial void LogDeleteFailed(ILogger logger, string storagePath, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "A storage path outside the storage root was refused for deletion.")]
    private static partial void LogRefused(ILogger logger);
}
