using System.Security.Cryptography;
using System.Text;
using DocuMind.Domain.Common;
using DocuMind.Infrastructure.Documents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocuMind.Api.IntegrationTests;

/// <summary>A1, A3, A14: the real file system. The upload is hashed and counted while it is written and lands under a random name.</summary>
public sealed class LocalFileStorageTests : IDisposable
{
    private static readonly byte[] Header = "%PDF-"u8.ToArray();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "documind-storage-" + Guid.NewGuid().ToString("N"));
    private readonly LocalFileStorage _storage;

    public LocalFileStorageTests()
    {
        _storage = new LocalFileStorage(Options.Create(new StorageOptions { RootPath = _root }), NullLogger<LocalFileStorage>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static MemoryStream Stream(string text) => new(Encoding.ASCII.GetBytes(text));

    private string[] AllFiles() => Directory.Exists(_root) ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public async Task The_file_is_stored_under_the_folder_with_a_random_pdf_name_and_nothing_else_is_left()
    {
        var folder = Guid.NewGuid();

        var result = await _storage.SaveAsync(folder, Header, Stream("1.7 the rest of the file"), 10_000, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        var stored = result.Value;
        stored.StoragePath.ShouldStartWith(folder.ToString("N") + "/");
        stored.StoragePath.ShouldEndWith(".pdf");
        Path.GetFileNameWithoutExtension(stored.StoragePath).Length.ShouldBe(32); // a random guid, nothing the user chose
        File.Exists(Path.Combine(_root, stored.StoragePath)).ShouldBeTrue();
        AllFiles().ShouldHaveSingleItem(); // the temporary file was moved, not copied
    }

    [Fact]
    public async Task The_header_and_the_rest_are_written_in_order_and_the_size_and_sha256_describe_them()
    {
        var result = await _storage.SaveAsync(Guid.NewGuid(), Header, Stream("1.7 body"), 10_000, CancellationToken.None);

        var bytes = await File.ReadAllBytesAsync(Path.Combine(_root, result.Value.StoragePath));
        Encoding.ASCII.GetString(bytes).ShouldBe("%PDF-1.7 body");
        result.Value.SizeBytes.ShouldBe(bytes.Length);
        result.Value.Sha256.ShouldBe(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    [Fact]
    public async Task A_big_file_is_streamed_through_intact()
    {
        var body = new byte[3 * 1024 * 1024 + 17];
        Random.Shared.NextBytes(body);

        var result = await _storage.SaveAsync(Guid.NewGuid(), Header, new MemoryStream(body), 10 * 1024 * 1024, CancellationToken.None);

        var stored = await File.ReadAllBytesAsync(Path.Combine(_root, result.Value.StoragePath));
        stored.Length.ShouldBe(Header.Length + body.Length);
        stored.AsSpan(Header.Length).SequenceEqual(body).ShouldBeTrue();
        result.Value.Sha256.ShouldBe(Convert.ToHexString(SHA256.HashData(stored)).ToLowerInvariant());
    }

    [Fact]
    public async Task More_bytes_than_the_cap_are_refused_and_nothing_remains_on_disk()
    {
        var result = await _storage.SaveAsync(Guid.NewGuid(), Header, new MemoryStream(new byte[2000]), 1000, CancellationToken.None);

        result.Error.Type.ShouldBe(ErrorType.PayloadTooLarge);
        AllFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_file_exactly_at_the_cap_is_stored_and_one_byte_more_is_not()
    {
        var atCap = await _storage.SaveAsync(Guid.NewGuid(), Header, new MemoryStream(new byte[995]), 1000, CancellationToken.None);
        var over = await _storage.SaveAsync(Guid.NewGuid(), Header, new MemoryStream(new byte[996]), 1000, CancellationToken.None);

        atCap.IsSuccess.ShouldBeTrue();
        atCap.Value.SizeBytes.ShouldBe(1000);
        over.IsFailure.ShouldBeTrue();
        AllFiles().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_cancelled_upload_leaves_no_file_behind()
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new CancellingStream(cancellation);

        await Should.ThrowAsync<OperationCanceledException>(
            () => _storage.SaveAsync(Guid.NewGuid(), Header, stream, 10_000, cancellation.Token));

        AllFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_stream_that_fails_half_way_leaves_no_file_behind()
    {
        await Should.ThrowAsync<IOException>(
            () => _storage.SaveAsync(Guid.NewGuid(), Header, new FailingStream(), 10_000, CancellationToken.None));

        AllFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task Two_uploads_of_the_same_content_get_different_names()
    {
        var folder = Guid.NewGuid();

        var first = await _storage.SaveAsync(folder, Header, Stream("same"), 10_000, CancellationToken.None);
        var second = await _storage.SaveAsync(folder, Header, Stream("same"), 10_000, CancellationToken.None);

        second.Value.StoragePath.ShouldNotBe(first.Value.StoragePath);
        second.Value.Sha256.ShouldBe(first.Value.Sha256);
    }

    [Fact]
    public async Task A_stored_file_can_be_deleted_and_deleting_it_again_is_harmless()
    {
        var stored = (await _storage.SaveAsync(Guid.NewGuid(), Header, Stream("x"), 10_000, CancellationToken.None)).Value;

        await _storage.DeleteAsync(stored.StoragePath, CancellationToken.None);
        await _storage.DeleteAsync(stored.StoragePath, CancellationToken.None);

        File.Exists(Path.Combine(_root, stored.StoragePath)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("../outside.pdf")]
    [InlineData("a/../../outside.pdf")]
    public async Task A_path_that_leaves_the_root_never_deletes_anything(string traversal)
    {
        Directory.CreateDirectory(_root);
        var outside = Path.Combine(Path.GetDirectoryName(_root)!, "outside.pdf");
        await File.WriteAllTextAsync(outside, "must survive");
        try
        {
            await _storage.DeleteAsync(traversal, CancellationToken.None);

            File.Exists(outside).ShouldBeTrue();
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task An_absolute_path_never_deletes_anything()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "documind-keep-" + Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllTextAsync(elsewhere, "must survive");
        try
        {
            await _storage.DeleteAsync(elsewhere, CancellationToken.None);

            File.Exists(elsewhere).ShouldBeTrue();
        }
        finally
        {
            File.Delete(elsewhere);
        }
    }

    [Fact]
    public async Task Deleting_with_an_empty_path_does_nothing()
    {
        await _storage.DeleteAsync(string.Empty, CancellationToken.None);
        await _storage.DeleteAsync("   ", CancellationToken.None);
    }

    [Fact]
    public async Task On_linux_the_worker_user_can_read_what_the_api_wrote()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // POSIX modes only; the Linux CI job runs this
        }

        var stored = (await _storage.SaveAsync(Guid.NewGuid(), Header, Stream("x"), 10_000, CancellationToken.None)).Value;
        var file = Path.Combine(_root, stored.StoragePath);

        File.GetUnixFileMode(file).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.GetUnixFileMode(Path.GetDirectoryName(file)!).HasFlag(UnixFileMode.OtherExecute).ShouldBeTrue();
    }

    private sealed class CancellingStream(CancellationTokenSource source) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            source.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingStream : Stream
    {
        private int _reads;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_reads++ > 0)
            {
                throw new IOException("the connection was reset");
            }

            buffer.Span[..10].Fill(1);
            return ValueTask.FromResult(10);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_root_with_a_trailing_separator_still_deletes_the_files_it_stored()
    {
        // "/data/files/" used to make every path look like it was outside the root: the delete was refused, the file stayed and the
        // request still answered 204.
        var storage = new LocalFileStorage(
            Options.Create(new StorageOptions { RootPath = _root + Path.DirectorySeparatorChar }), NullLogger<LocalFileStorage>.Instance);
        var stored = (await storage.SaveAsync(Guid.NewGuid(), Header, Stream("1.7 body"), 10_000, CancellationToken.None)).Value;
        File.Exists(Path.Combine(_root, stored.StoragePath)).ShouldBeTrue();

        await storage.DeleteAsync(stored.StoragePath, CancellationToken.None);

        File.Exists(Path.Combine(_root, stored.StoragePath)).ShouldBeFalse();
    }
}
