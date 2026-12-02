using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs.Lab;

/// <summary>
/// A read-only stream with bytes changed in memory: writes go through <see cref="Patch"/> into copy-on-write granules, reads see them over
/// the base stream, which is never written. <see cref="CanWrite"/> is false, so the file system opens it as read-only.
/// </summary>
internal sealed class PatchStream : SparseStream
{
    private const int Granule = 4096;
    private readonly Stream _inner;
    private readonly bool _ownsInner;
    private readonly Dictionary<long, byte[]> _granules = [];
    private long _position;

    public PatchStream(Stream inner, bool ownsInner = false)
    {
        _inner = inner;
        _ownsInner = ownsInner;
    }

    public int PatchedGranules => _granules.Count;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _position;
        set => _position = value;
    }

    public override IEnumerable<StreamExtent> Extents =>
        _inner is SparseStream sparse ? sparse.Extents : [new StreamExtent(0, _inner.Length)];

    /// <summary>Changes the bytes at <paramref name="offset"/> (in memory only).</summary>
    public void Patch(long offset, ReadOnlySpan<byte> bytes)
    {
        if (offset < 0 || offset + bytes.Length > Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "The patch lies outside the stream.");
        }

        for (var granule = offset / Granule; granule * Granule < offset + bytes.Length; granule++)
        {
            if (!_granules.TryGetValue(granule, out var current))
            {
                current = new byte[Granule];
                ReadInner(granule * Granule, current);
                _granules[granule] = current;
            }

            var start = Math.Max(offset, granule * Granule);
            var end = Math.Min(offset + bytes.Length, (granule + 1) * Granule);
            bytes.Slice((int)(start - offset), (int)(end - start)).CopyTo(current.AsSpan((int)(start - granule * Granule)));
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var count = (int)Math.Max(0, Math.Min(buffer.Length, Length - _position));
        if (count == 0)
        {
            return 0;
        }

        var read = ReadInner(_position, buffer.Slice(0, count));
        for (var granule = _position / Granule; granule * Granule < _position + read; granule++)
        {
            if (!_granules.TryGetValue(granule, out var bytes))
            {
                continue;
            }

            var start = Math.Max(_position, granule * Granule);
            var end = Math.Min(_position + read, (granule + 1) * Granule);
            bytes.AsSpan((int)(start - granule * Granule), (int)(end - start)).CopyTo(buffer.Slice((int)(start - _position)));
        }

        _position += read;
        return read;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Read(buffer.Span));

    public override long Seek(long offset, SeekOrigin origin)
    {
        _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("The overlay is read-only; use Patch.");

    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException("The overlay is read-only; use Patch.");

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The overlay is read-only; use Patch.");

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsInner)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private int ReadInner(long offset, Span<byte> buffer)
    {
        // Through an array: Stream.Read(Span<byte>) is not there on .NET Framework.
        var bytes = new byte[buffer.Length];
        _inner.Position = offset;
        var total = 0;
        while (total < bytes.Length)
        {
            var read = _inner.Read(bytes, total, bytes.Length - total);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        bytes.AsSpan(0, total).CopyTo(buffer);
        return total;
    }
}

/// <summary>One attribute of a file record, as the test-side walker sees it.</summary>
internal sealed record RecordAttribute(int Offset, uint Type, int Length, bool NonResident, string Name);

/// <summary>
/// An NTFS volume with bytes changed in memory, to give a test the on-disk condition it needs without an image of its own. The base is never
/// written. NTFS has no checksum chain: what it checks is each multi-sector structure's update sequence (every 512-byte stride of a file record
/// or index buffer ends in the update sequence number, the original bytes are kept in the update sequence array). So
/// <see cref="EditRecord"/> and <see cref="EditIndexBuffer"/> undo the fixups, apply the edit, and apply them again with the next sequence
/// number; a file record the MFT mirror holds is written there too. With <c>reseal: false</c> the edited bytes are written without fixups,
/// which the reader must refuse. Tests find what they edit through the reader (file ids, attributes), not at fixed offsets.
/// The MFT's own runs are read from record 0 at the boot sector's MFT cluster by this class's own decoder, independent of the reader.
/// </summary>
internal sealed class NtfsImageOverlay : IDisposable
{
    public const int Stride = 512;

    private readonly List<(long Vcn, long Lcn, long Clusters)> _mftRuns;

    private NtfsImageOverlay(PatchStream stream)
    {
        Stream = stream;
        var boot = Read(0, 512);
        BytesPerSector = BitConverter.ToUInt16(boot, 0x0B);
        var spc = boot[0x0D];
        ClusterSize = BytesPerSector * (spc <= 0x80 ? spc : 1 << (256 - spc));
        MftCluster = BitConverter.ToInt64(boot, 0x30);
        MirrorCluster = BitConverter.ToInt64(boot, 0x38);
        RecordSize = SizeFromBoot((sbyte)boot[0x40]);
        IndexBufferSize = SizeFromBoot((sbyte)boot[0x44]);

        var record0 = Unprotect(Read(MftCluster * ClusterSize, RecordSize));
        var data = Attributes(record0).First(a => a.Type == 0x80 && a.Name.Length == 0);
        _mftRuns = DecodeRuns(record0, data.Offset);

        // The mirror holds as many records as its data attribute is long (at least the first four).
        var record1 = ReadRecord(1);
        var mirrorData = Attributes(record1).FirstOrDefault(a => a.Type == 0x80 && a.Name.Length == 0);
        MirrorRecords = mirrorData is { NonResident: true } ? (int)(BitConverter.ToInt64(record1, mirrorData.Offset + 0x30) / RecordSize) : 4;
    }

    public PatchStream Stream { get; }

    public int BytesPerSector { get; }

    public int ClusterSize { get; }

    public int RecordSize { get; }

    public int IndexBufferSize { get; }

    public long MftCluster { get; }

    public long MirrorCluster { get; }

    public int MirrorRecords { get; }

    /// <summary>An overlay on an NTFS volume stream (a partition, not a whole disk).</summary>
    public static NtfsImageOverlay Create(Stream volume, bool ownsVolume = false) => new(new PatchStream(volume, ownsVolume));

    public void Dispose() => Stream.Dispose();

    /// <summary>Mounts the overlay. The overlay keeps owning its stream.</summary>
    public NtfsFileSystem Mount(NtfsJournalMode journalMode = NtfsJournalMode.Ignore)
    {
        Stream.Position = 0;
        var fs = new NtfsFileSystem(Stream, journalMode);
        fs.NtfsOptions.HideHiddenFiles = false;
        fs.NtfsOptions.HideSystemFiles = false;
        return fs;
    }

    public byte[] Read(long offset, int length)
    {
        var bytes = new byte[length];
        Stream.Position = offset;
        var total = 0;
        while (total < length)
        {
            var read = Stream.Read(bytes, total, length - total);
            if (read == 0)
            {
                throw new EndOfStreamException($"Read past the end at 0x{offset + total:X}.");
            }

            total += read;
        }

        return bytes;
    }

    /// <summary>Writes bytes as they are: no fixups are applied (what a test of a fixup failure wants).</summary>
    public void Write(long offset, ReadOnlySpan<byte> bytes) => Stream.Patch(offset, bytes);

    /// <summary>The record number of a path (the low 48 bits of its file reference), found through the reader.</summary>
    public static long RecordOf(NtfsFileSystem reference, string path) => reference.GetFileId(path) & 0xFFFFFFFFFFFFL;

    /// <summary>A file record as stored (fixups applied, as on disk).</summary>
    public byte[] ReadRecordRaw(long record)
    {
        var bytes = new byte[RecordSize];
        foreach (var (offset, length, at) in MftSegments(record))
        {
            Read(offset, length).CopyTo(bytes, at);
        }

        return bytes;
    }

    /// <summary>A file record with its fixups undone (the bytes the record means).</summary>
    public byte[] ReadRecord(long record) => Unprotect(ReadRecordRaw(record));

    /// <summary>Writes a file record's bytes as they are (no fixups), to the MFT only.</summary>
    public void WriteRecordRaw(long record, byte[] bytes)
    {
        foreach (var (offset, length, at) in MftSegments(record))
        {
            Write(offset, bytes.AsSpan(at, length));
        }
    }

    /// <summary>
    /// Edits a file record: the fixups are undone, <paramref name="edit"/> runs on the meaning, and with <paramref name="reseal"/> the fixups
    /// are applied again with the next update sequence number (else the edited bytes are written without them). A record the MFT mirror holds is
    /// written there too.
    /// </summary>
    public void EditRecord(long record, Action<byte[]> edit, bool reseal = true)
    {
        var raw = ReadRecordRaw(record);
        var bytes = Unprotect(raw);
        edit(bytes);
        if (reseal)
        {
            Protect(bytes, NextSequenceNumber(raw));
        }

        WriteRecordRaw(record, bytes);
        if (record < MirrorRecords)
        {
            Write(MirrorCluster * ClusterSize + record * RecordSize, bytes);
        }
    }

    /// <summary>Edits an index buffer ("INDX") at a volume offset the way <see cref="EditRecord"/> edits a file record.</summary>
    public void EditIndexBuffer(long offset, Action<byte[]> edit, bool reseal = true)
    {
        var raw = Read(offset, IndexBufferSize);
        var bytes = Unprotect(raw);
        edit(bytes);
        if (reseal)
        {
            Protect(bytes, NextSequenceNumber(raw));
        }

        Write(offset, bytes);
    }

    /// <summary>
    /// The volume offset of the first index buffer ($I30 index allocation) of a directory whose first entry is a long name (not an 8.3 name, which
    /// listings hide, so damage there would go unseen), found from the directory's file record. Index buffers of at least a cluster only.
    /// </summary>
    public long IndexBufferOffset(NtfsFileSystem reference, string directory)
    {
        var record = ReadRecord(RecordOf(reference, directory));
        var allocation = Attributes(record).FirstOrDefault(a => a.Type == 0xA0 && a.Name == "$I30")
            ?? throw new InvalidOperationException($"'{directory}' has no index allocation (too few entries for an index buffer).");
        foreach (var run in DecodeRuns(record, allocation.Offset).Where(r => r.Lcn >= 0))
        {
            for (var offset = run.Lcn * ClusterSize; offset < (run.Lcn + run.Clusters) * ClusterSize; offset += Math.Max(IndexBufferSize, ClusterSize))
            {
                var buffer = Read(offset, IndexBufferSize);
                if (System.Text.Encoding.ASCII.GetString(buffer, 0, 4) != "INDX")
                {
                    continue;
                }

                buffer = Unprotect(buffer);
                var entry = 0x18 + BitConverter.ToInt32(buffer, 0x18);
                if ((buffer[entry + 12] & 2) == 0 && buffer[entry + 0x10 + 0x41] != 2)
                {
                    return offset;
                }
            }
        }

        throw new InvalidOperationException($"'{directory}' has no index buffer that starts with a long name.");
    }

    /// <summary>The update sequence number that follows the one in <paramref name="raw"/> (0 is skipped, as NTFS does).</summary>
    public static ushort NextSequenceNumber(byte[] raw)
    {
        var usn = BitConverter.ToUInt16(raw, BitConverter.ToUInt16(raw, 4));
        return (ushort)(usn == 0xFFFF ? 1 : usn + 1);
    }

    /// <summary>Undoes the fixups of a multi-sector structure; throws when a stride does not end in the sequence number.</summary>
    public static byte[] Unprotect(byte[] raw)
    {
        var bytes = (byte[])raw.Clone();
        var offset = BitConverter.ToUInt16(bytes, 4);
        var count = BitConverter.ToUInt16(bytes, 6);
        var usn = BitConverter.ToUInt16(bytes, offset);
        for (var i = 1; i < count; i++)
        {
            var tail = i * Stride - 2;
            if (BitConverter.ToUInt16(bytes, tail) != usn)
            {
                throw new InvalidDataException($"Stride {i} does not end in the update sequence number 0x{usn:X4}.");
            }

            bytes[tail] = bytes[offset + 2 * i];
            bytes[tail + 1] = bytes[offset + 2 * i + 1];
        }

        return bytes;
    }

    /// <summary>Applies the fixups with <paramref name="usn"/>: keeps each stride's last two bytes in the array and writes the number there.</summary>
    public static void Protect(byte[] bytes, ushort usn)
    {
        var offset = BitConverter.ToUInt16(bytes, 4);
        var count = BitConverter.ToUInt16(bytes, 6);
        BitConverter.GetBytes(usn).CopyTo(bytes, offset);
        for (var i = 1; i < count; i++)
        {
            var tail = i * Stride - 2;
            bytes[offset + 2 * i] = bytes[tail];
            bytes[offset + 2 * i + 1] = bytes[tail + 1];
            BitConverter.GetBytes(usn).CopyTo(bytes, tail);
        }
    }

    /// <summary>The attributes of a file record (fixups undone), up to the end marker.</summary>
    public static IEnumerable<RecordAttribute> Attributes(byte[] record)
    {
        int offset = BitConverter.ToUInt16(record, 0x14);
        while (offset + 8 <= record.Length)
        {
            var type = BitConverter.ToUInt32(record, offset);
            if (type == 0xFFFFFFFF)
            {
                yield break;
            }

            var length = BitConverter.ToInt32(record, offset + 4);
            if (length <= 0 || offset + length > record.Length)
            {
                throw new InvalidDataException($"Attribute at 0x{offset:X} has length {length}.");
            }

            var nameLength = record[offset + 9];
            var name = nameLength == 0 ? string.Empty : System.Text.Encoding.Unicode.GetString(record, offset + BitConverter.ToUInt16(record, offset + 10), nameLength * 2);
            yield return new RecordAttribute(offset, type, length, record[offset + 8] != 0, name);
            offset += length;
        }
    }

    /// <summary>Offset of a resident attribute's value in the record.</summary>
    public static int ValueOffset(byte[] record, RecordAttribute attribute) => attribute.Offset + BitConverter.ToUInt16(record, attribute.Offset + 0x14);

    /// <summary>Offset of a non-resident attribute's mapping pairs in the record.</summary>
    public static int RunsOffset(byte[] record, RecordAttribute attribute) => attribute.Offset + BitConverter.ToUInt16(record, attribute.Offset + 0x20);

    /// <summary>The runs of a non-resident attribute: starting VCN, LCN (-1 for a hole) and length in clusters.</summary>
    public static List<(long Vcn, long Lcn, long Clusters)> DecodeRuns(byte[] record, int attributeOffset)
    {
        var runs = new List<(long, long, long)>();
        var position = attributeOffset + BitConverter.ToUInt16(record, attributeOffset + 0x20);
        long vcn = BitConverter.ToInt64(record, attributeOffset + 0x10), lcn = 0;
        while (record[position] != 0)
        {
            var header = record[position++];
            int lengthSize = header & 0xF, offsetSize = header >> 4;
            var length = ReadSigned(record, position, lengthSize);
            position += lengthSize;
            if (offsetSize == 0)
            {
                runs.Add((vcn, -1, length));
            }
            else
            {
                lcn += ReadSigned(record, position, offsetSize);
                runs.Add((vcn, lcn, length));
            }

            position += offsetSize;
            vcn += length;
        }

        return runs;
    }

    private static long ReadSigned(byte[] bytes, int offset, int size)
    {
        long value = 0;
        for (var i = size - 1; i >= 0; i--)
        {
            value = (value << 8) | bytes[offset + i];
        }

        var shift = 64 - 8 * size;
        return size == 0 ? 0 : (value << shift) >> shift;
    }

    private int SizeFromBoot(sbyte value) => value > 0 ? value * ClusterSize : 1 << -value;

    /// <summary>Where a record's bytes are: volume offset, length and offset in the record, piece by piece over the MFT's runs.</summary>
    private IEnumerable<(long Offset, int Length, int At)> MftSegments(long record)
    {
        var start = record * RecordSize;
        var done = 0;
        while (done < RecordSize)
        {
            var position = start + done;
            var vcn = position / ClusterSize;
            var run = _mftRuns.FirstOrDefault(r => vcn >= r.Vcn && vcn < r.Vcn + r.Clusters);
            if (run.Clusters == 0 || run.Lcn < 0)
            {
                throw new InvalidOperationException($"Record {record} is outside the MFT's runs.");
            }

            var runEnd = (run.Vcn + run.Clusters) * ClusterSize;
            var length = (int)Math.Min(RecordSize - done, runEnd - position);
            yield return ((run.Lcn - run.Vcn) * ClusterSize + position, length, done);
            done += length;
        }
    }
}

/// <summary>
/// A small NTFS volume DiscUtils formats in memory, the base of the overlay and parser tests when no lab image is needed: a resident and a
/// non-resident file, a file with a named stream, a directory with enough names for index buffers, and a hard link.
/// </summary>
internal static class NtfsTestVolume
{
    public const string Resident = "small.txt";
    public const string NonResident = "victim.bin";
    public const string WithStream = "ads.bin";
    public const string Directory = "dir";
    public const int DirectoryEntries = 300;

    private static readonly Lazy<byte[]> Image = new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    public static byte[] NonResidentContent { get; } = Seeded(300000, 1);

    public static NtfsImageOverlay Overlay() => NtfsImageOverlay.Create(new MemoryStream(Image.Value, writable: false), ownsVolume: true);

    private static byte[] Build()
    {
        const long Size = 64L << 20;
        var stream = new MemoryStream();
        stream.SetLength(Size);
        using (var fs = NtfsFileSystem.Format(stream, "overlay", Geometry.FromCapacity(Size), 0, Size / 512))
        {
            Write(fs, Resident, System.Text.Encoding.ASCII.GetBytes("small resident file"));
            Write(fs, NonResident, NonResidentContent);
            Write(fs, WithStream, Seeded(1000, 2));
            Write(fs, WithStream + ":side", Seeded(5000, 3));
            fs.CreateDirectory(Directory);
            for (var i = 0; i < DirectoryEntries; i++)
            {
                Write(fs, $@"{Directory}\file-{i:D4}-with-a-longer-name.txt", System.Text.Encoding.ASCII.GetBytes($"file {i}"));
            }

            fs.CreateHardLink(NonResident, "link.bin");
        }

        return stream.ToArray();
    }

    internal static byte[] Seeded(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static void Write(NtfsFileSystem fs, string path, byte[] bytes)
    {
        using var file = fs.OpenFile(path, FileMode.Create, FileAccess.Write);
        file.Write(bytes, 0, bytes.Length);
    }
}
