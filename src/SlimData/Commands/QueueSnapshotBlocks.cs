using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using DotNext.IO;
using Microsoft.Win32.SafeHandles;

namespace SlimData.Commands;

/// <summary>Coalesce untouched FIFO entries without changing the historical queue encoding.</summary>
internal sealed partial class QueueSnapshotBlocks : IDisposable
{
    private readonly byte[] _buffer;
    private readonly MemoryStream _block;
    private readonly BinaryWriter _encoder;
    private readonly FileStream? _clone;
    private readonly byte[]? _previous;

    internal QueueSnapshotBlocks(FileStream? clone, bool small = false)
    {
        _buffer = new byte[small ? 32 * 1024 : 64 * 1024];
        _block = new MemoryStream(_buffer, writable: true);
        _encoder = new BinaryWriter(_block, Encoding.UTF8, leaveOpen: true);
        if (clone is not null)
        {
            _clone = clone;
            _previous = new byte[_buffer.Length];
        }
    }

    internal static bool SupportsClone => OperatingSystem.IsMacOS() ||
        (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64);

    internal long ComparedBlocks { get; private set; }
    internal long ReusedBlocks { get; private set; }
    internal long WrittenBlocks { get; private set; }
    internal long ComparedBytes { get; private set; }
    internal long ReusedBytes { get; private set; }

    internal bool TryAppend(QueueElement item)
    {
        if (!item.RetryQueueElements.IsEmpty || item.Value.Length >= _buffer.Length || item.Id.Length > 1024)
            return false;
        int idLength = Encoding.UTF8.GetByteCount(item.Id);
        long bound = 5L + item.Value.Length + 4 + idLength + 8 + 4 + 12 +
            4L * item.TimeoutRetriesSeconds.Length + 4L * item.HttpStatusRetries.Count;
        if (_block.Position + bound > _buffer.Length)
            return false;
        _encoder.Write7BitEncodedInt(item.Value.Length);
        _encoder.Write(item.Value.Span);
        _encoder.Write(idLength);
        _block.Position += Encoding.UTF8.GetBytes(item.Id, _buffer.AsSpan((int)_block.Position));
        _encoder.Write(BinaryPrimitives.ReverseEndianness(item.InsertTimeStamp));
        _encoder.Write(item.HttpTimeoutSeconds);
        _encoder.Write(item.TimeoutRetriesSeconds.Length);
        foreach (int value in item.TimeoutRetriesSeconds) _encoder.Write(value);
        _encoder.Write(0);
        _encoder.Write(item.HttpStatusRetries.Count);
        foreach (int value in item.HttpStatusRetries) _encoder.Write(value);
        return true;
    }

    internal async ValueTask FlushAsync<TWriter>(TWriter writer, CancellationToken token)
        where TWriter : notnull, IAsyncBinaryWriter
    {
        int length = (int)_block.Position;
        if (length == 0) return;
        token.ThrowIfCancellationRequested();
        // Compare the actual bytes of our private clone at this exact offset.
        // Inserts, removals and changed header lengths can shift every block.
        if (_clone is not null && length >= 4096 &&
            await RandomAccess.ReadAsync(_clone.SafeFileHandle, _previous.AsMemory(0, length), _clone.Position, token)
                .ConfigureAwait(false) == length &&
            MatchesPrevious(length))
        {
            _clone.Position += length;
            ReusedBlocks++;
            ReusedBytes += length;
        }
        else
        {
            await writer.WriteAsync(_buffer.AsMemory(0, length), null, token).ConfigureAwait(false);
            WrittenBlocks++;
        }
        _block.Position = 0;
    }

    private bool MatchesPrevious(int length)
    {
        ComparedBlocks++;
        ComparedBytes += length;
        return _buffer.AsSpan(0, length).SequenceEqual(_previous.AsSpan(0, length));
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _block.Dispose();
    }

    internal static bool CloneMac(string? source, string destination) =>
        source is not null && OperatingSystem.IsMacOS() && CloneFile(source, destination, 0) == 0;

    internal static bool CloneLinux(string? source, FileStream destination)
    {
        if (source is null || !OperatingSystem.IsLinux() ||
            RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            return false;
        try
        {
            using SafeFileHandle original = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            const uint FileClone = 0x40049409; // Linux FICLONE, asm-generic/ioctls.h
            return CloneDescriptor(destination.SafeFileHandle, FileClone, original) == 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "clonefile", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int CloneFile(string source, string destination, uint flags);

    [LibraryImport("libc", EntryPoint = "ioctl")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int CloneDescriptor(SafeFileHandle destination, nuint request, SafeFileHandle source);
}
