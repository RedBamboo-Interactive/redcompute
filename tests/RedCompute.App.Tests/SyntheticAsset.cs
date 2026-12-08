using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using RedCompute.NodeLink.Assets;

namespace RedCompute.App.Tests;

/// <summary>
/// Deterministic file bytes of any size up to 4 GiB with no disk behind them (S8 large media M5, brief section 7): byte
/// <c>p</c> is byte <c>p mod 8</c> of SplitMix64(<c>p / 8</c>), so every 8-byte word, and every 1 MiB block, differs from
/// every other by its whole position (block identity uses the full block index, never only its low bits). The block list,
/// root and SHA-256 of a size are computed once per test process by streaming the bytes (<see cref="Of"/>).
/// </summary>
internal sealed class SyntheticAsset
{
    private static readonly ConcurrentDictionary<long, Lazy<SyntheticAsset>> Cache = new();

    private SyntheticAsset(long size, byte[] list, string sha256)
    {
        Size = size;
        List = list;
        Sha256 = sha256;
        Root = AssetBlocks.Root(AssetBlocks.BlockSize, size, list);
    }

    public long Size { get; }

    /// <summary>The block list (32 bytes per 1 MiB block).</summary>
    public byte[] List { get; }

    public string Root { get; }

    public string Sha256 { get; }

    /// <summary>A write's body length: the list, then the file.</summary>
    public long BodyLength => List.LongLength + Size;

    /// <summary>The asset of <paramref name="size"/> bytes, its list and hashes computed once (a 4 GiB one hashes for a while).</summary>
    public static SyntheticAsset Of(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return Cache.GetOrAdd(size, s => new Lazy<SyntheticAsset>(() => Compute(s))).Value;
    }

    /// <summary>Fills <paramref name="into"/> with the bytes at <paramref name="offset"/>.</summary>
    public static void Fill(long offset, Span<byte> into)
    {
        Span<byte> word = stackalloc byte[8];
        var i = 0;
        while (i < into.Length)
        {
            var position = offset + i;
            BinaryPrimitives.WriteUInt64LittleEndian(word, SplitMix64((ulong)position >> 3));
            var within = (int)(position & 7);
            var take = Math.Min(8 - within, into.Length - i);
            word.Slice(within, take).CopyTo(into[i..]);
            i += take;
        }
    }

    /// <summary>Block <paramref name="index"/>'s bytes (the last one short).</summary>
    public byte[] Block(long index)
    {
        var start = index * AssetBlocks.BlockSize;
        var bytes = new byte[(int)Math.Min(AssetBlocks.BlockSize, Size - start)];
        Fill(start, bytes);
        return bytes;
    }

    /// <summary>Block <paramref name="index"/>'s entry in the list, lower-case hex.</summary>
    public string BlockSha256(long index) => Convert.ToHexStringLower(List.AsSpan((int)(index * AssetBlocks.HashBytes), AssetBlocks.HashBytes));

    /// <summary>The whole file as a read-only stream.</summary>
    public Stream Open() => new Reader(Size);

    /// <summary>Every byte, in memory (small sizes only).</summary>
    public byte[] ToArray()
    {
        var bytes = new byte[checked((int)Size)];
        Fill(0, bytes);
        return bytes;
    }

    private static SyntheticAsset Compute(long size)
    {
        var list = new byte[AssetBlocks.ListBytes(size)];
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[AssetBlocks.BlockSize];
        for (long index = 0, start = 0; start < size; index++, start += AssetBlocks.BlockSize)
        {
            var length = (int)Math.Min(AssetBlocks.BlockSize, size - start);
            Fill(start, block.AsSpan(0, length));
            SHA256.HashData(block.AsSpan(0, length), list.AsSpan((int)(index * AssetBlocks.HashBytes), AssetBlocks.HashBytes));
            whole.AppendData(block, 0, length);
        }
        return new SyntheticAsset(size, list, Convert.ToHexStringLower(whole.GetHashAndReset()));
    }

    private static ulong SplitMix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    private sealed class Reader(long size) : Stream
    {
        private long _position;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var take = (int)Math.Min(buffer.Length, size - _position);
            if (take <= 0) return 0;
            Fill(_position, buffer[..take]);
            _position += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// A write's body as the kernel sends it (its block list, then the file) with its exact <c>Content-Length</c>, streamed from
/// a <see cref="SyntheticAsset"/>. With <paramref name="holdAt"/> it flushes what precedes that body offset and waits
/// for <see cref="Release"/> (or <see cref="Fail"/>) before sending the rest: a transfer held mid-body.
/// </summary>
internal sealed class SyntheticWriteContent(SyntheticAsset asset, long? holdAt = null, long? declaredLength = null) : HttpContent
{
    private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the body up to <c>holdAt</c> was sent and flushed.</summary>
    public Task Held => _held.Task;

    /// <summary>Whether the transport ever asked for the body (an <c>Expect: 100-continue</c> refusal never does).</summary>
    public bool Started { get; private set; }

    public void Release() => _release.TrySetResult(true);

    /// <summary>The rest of the body is never sent: the send fails.</summary>
    public void Fail() => _release.TrySetResult(false);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        Started = true;
        var buffer = new byte[256 * 1024];
        long sent = 0;
        var total = asset.BodyLength;
        var hold = holdAt ?? -1;
        while (sent < total)
        {
            if (sent == hold)
            {
                await stream.FlushAsync();
                _held.TrySetResult();
                if (!await _release.Task.WaitAsync(TimeSpan.FromSeconds(60)))
                    throw new IOException("The test let this body go unsent.");
            }
            var limit = hold > sent ? hold : total;
            var take = (int)Math.Min(buffer.Length, limit - sent);
            if (sent < asset.List.LongLength)
            {
                take = (int)Math.Min(take, asset.List.LongLength - sent);
                asset.List.AsSpan((int)sent, take).CopyTo(buffer);
            }
            else
            {
                SyntheticAsset.Fill(sent - asset.List.LongLength, buffer.AsSpan(0, take));
            }
            await stream.WriteAsync(buffer.AsMemory(0, take));
            sent += take;
        }
        if (hold == total)
        {
            await stream.FlushAsync();
            _held.TrySetResult();
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = declaredLength ?? asset.BodyLength;
        return true;
    }
}
