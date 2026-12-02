using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Ntfs.Internals;
using DiscUtils.Streams;
using static LibraryTests.Compression.NativeCompression;

namespace LibraryTests.Ntfs;

/// <summary>
/// How <see cref="WofStream"/> reads a WOF-compressed file's chunks, as Windows does: a chunk with no stored data reads as zeros,
/// a chunk stored at full size is copied, and a chunk that does not decompress to its full size is an error rather than short data.
/// </summary>
public class WofStreamTest
{
    private const int ChunkOrder = 12; // XPRESS4K
    private const int ChunkSize = 1 << ChunkOrder;

    /// <summary>Lays out a WofCompressedData stream: a table of 32-bit chunk end offsets (all but the first chunk's start), then the chunks.</summary>
    private static WofStream Open(long length, params byte[][] chunks)
    {
        var tableSize = (chunks.Length - 1) * sizeof(uint);
        var table = new long[chunks.Length - 1];
        var data = new MemoryStream();
        long end = 0;
        for (var i = 0; i < chunks.Length - 1; i++)
        {
            end += chunks[i].Length;
            table[i] = end;
            data.Write(BitConverter.GetBytes((uint)end), 0, sizeof(uint));
        }

        foreach (var chunk in chunks)
        {
            data.Write(chunk, 0, chunk.Length);
        }

        return new WofStream(length, ChunkOrder, ChunkSize, chunks.Length, tableSize, table, Wof.CompressionFormat.XPress4K,
            SparseStream.FromStream(data, Ownership.Dispose));
    }

    private static byte[] Pattern(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)((i + seed) * 7 % 251)).ToArray();

    [Fact]
    public void AChunkWithNoStoredDataReadsAsZeros()
    {
        var stored = Pattern(ChunkSize, 1);
        using var stream = Open(2 * ChunkSize, [], stored);

        var buffer = Enumerable.Repeat((byte)0xAA, 2 * ChunkSize).ToArray();
        Assert.Equal(buffer.Length, stream.Read(buffer, 0, buffer.Length));
        Assert.Equal([.. new byte[ChunkSize], .. stored], buffer);
    }

    [Fact]
    public void AChunkStoredAtFullSizeIsCopied()
    {
        var first = Pattern(ChunkSize, 1);
        var last = Pattern(100, 2);
        using var stream = Open(ChunkSize + 100, first, last);

        var buffer = new byte[ChunkSize + 100];
        Assert.Equal(buffer.Length, stream.Read(buffer.AsSpan()));
        Assert.Equal([.. first, .. last], buffer);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(300)]
    public void ACorruptChunkIsAnError(int garbageLength)
    {
        // The first chunk is shorter than the chunk size, so it is decompressed, and garbage does not decode to 4096 bytes.
        var garbage = Enumerable.Repeat((byte)0xFF, garbageLength).ToArray();
        using var stream = Open(2 * ChunkSize, garbage, Pattern(ChunkSize, 3));

        Assert.Throws<InvalidDataException>(() => stream.Read(new byte[2 * ChunkSize], 0, 2 * ChunkSize));
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => stream.Read(new byte[2 * ChunkSize].AsSpan()));
    }

    [Fact]
    public async Task ACorruptChunkIsAnErrorAsync()
    {
        using var stream = Open(2 * ChunkSize, [0x01, 0x02, 0x03], Pattern(ChunkSize, 3));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await stream.ReadAsync(new byte[2 * ChunkSize].AsMemory()));
    }

    /// <summary>Chunks compressed by Windows' own XPRESS Huffman compressor, one per 4096 bytes as WOF stores them, read back.</summary>
    [WindowsOnlyFact]
    public async Task ChunksCompressedByWindowsReadBack()
    {
        var data = Sample("text", 3 * ChunkSize + 1000);
        var chunks = Enumerable.Range(0, 4).Select(i =>
        {
            var length = Math.Min(ChunkSize, data.Length - i * ChunkSize);
            return NativeCompress(data, i * ChunkSize, length, ChunkSize, CompressionFormat.XpressHuff);
        }).ToArray();
        Assert.All(chunks.Take(3), c => Assert.True(c.Length < ChunkSize));

        using (var stream = Open(data.Length, chunks))
        {
            var buffer = new byte[data.Length];
            Assert.Equal(data.Length, stream.Read(buffer, 0, buffer.Length));
            Assert.Equal(data, buffer);
        }

        using (var stream = Open(data.Length, chunks))
        {
            var buffer = new byte[data.Length];
            Assert.Equal(data.Length, await stream.ReadAsync(buffer.AsMemory()));
            Assert.Equal(data, buffer);
        }

        // A chunk cut in half no longer decodes to its full size.
        chunks[1] = chunks[1].AsSpan(0, chunks[1].Length / 2).ToArray();
        using (var stream = Open(data.Length, chunks))
        {
            Assert.Throws<InvalidDataException>(() => stream.Read(new byte[data.Length], 0, data.Length));
        }
    }
}
