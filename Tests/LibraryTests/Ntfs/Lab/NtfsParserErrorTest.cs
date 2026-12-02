using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs.Lab;

/// <summary>
/// The parsers' error branches, reached through damage written into the volume DiscUtils formats in memory (<see cref="NtfsTestVolume"/>) by the
/// overlay. Each edit keeps the update sequence fixups intact (except where the fixup fields are the damage), so the damage reaches the parser
/// behind them. A damaged structure must be refused with an <see cref="IOException"/> (InvalidFileSystemException is one) within a few seconds:
/// not read as something else, not another exception type, and not a hang. A directory whose listing silently loses names counts as read as
/// something else.
/// <para>
/// <see cref="Bugs"/> lists the damage the reader does not refuse that way today, each with what it does instead, and
/// <see cref="KnownReaderBugsBehaveAsToday"/> pins that. When a fix lands, move the case to <see cref="Refused"/>.
/// </para>
/// </summary>
public class NtfsParserErrorTest
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>A damage: what to write, and what to do with the volume afterwards.</summary>
    private sealed record Damage(Action<NtfsImageOverlay, Records> Write, Action<NtfsFileSystem> Access);

    /// <summary>Record numbers and index buffer offsets of the test volume, found through the reader before the damage.</summary>
    private sealed record Records(long Resident, long NonResident, long Directory, long IndexBuffer);

    /// <summary>Damage the reader refuses with an IOException.</summary>
    private static readonly Dictionary<string, Damage> Refused = new()
    {
        ["boot sector: zero bytes per sector"] = new((o, _) => o.Write(0x0B, [0, 0]), _ => { }),
        ["boot sector: MFT cluster beyond the volume"] = new((o, _) => o.Write(0x30, BitConverter.GetBytes(long.MaxValue / 8192)), _ => { }),
        ["$MFT record: wrong signature"] = new((o, _) => o.EditRecord(0, b => b[0] = (byte)'X'), _ => { }),
        ["file record: wrong signature"] = new((o, r) => o.EditRecord(r.NonResident, b => b[0] = (byte)'X'), ReadNonResident),
        ["attribute: length 0"] = new((o, r) => o.EditRecord(r.NonResident, b => Put32(b, First(b, 0x10).Offset + 4, 0)), ReadNonResident),
        ["resident value: length beyond the attribute"] = new((o, r) => o.EditRecord(r.Resident, b => Put32(b, First(b, 0x80).Offset + 0x10, 0x10000)), ReadResident),
        ["resident value: offset beyond the attribute"] = new((o, r) => o.EditRecord(r.Resident, b => Put16(b, First(b, 0x80).Offset + 0x14, 0xFFF0)), ReadResident),
        ["mapping pairs: run beyond the volume"] = new((o, r) => o.EditRecord(r.NonResident, RunBeyondVolume), ReadNonResident),
        ["index buffer: wrong signature"] = new((o, r) => o.EditIndexBuffer(r.IndexBuffer, b => b[0] = (byte)'X'), ListDirectory),
    };

    /// <summary>Damage the reader may pass over, because it does not need the field: the data must still read as written.</summary>
    private static readonly Dictionary<string, Damage> Tolerated = new()
    {
        ["file record: used size beyond the record"] = new((o, r) => o.EditRecord(r.NonResident, b => Put32(b, 0x18, 0x10000)), ReadNonResidentExactly),
        // The reader steps from entry to entry by the key's length, not the entry's (leaf entries of $I30 carry nothing after the key).
        ["index entry: length 0"] = new((o, r) => o.EditIndexBuffer(r.IndexBuffer, b => Put16(b, FirstEntry(b) + 8, 0)), ListDirectory),
        ["index entry: length beyond the buffer"] = new((o, r) => o.EditIndexBuffer(r.IndexBuffer, b => Put16(b, FirstEntry(b) + 8, 0xFFF0)), ListDirectory),
    };

    /// <summary>
    /// Damage the reader does not refuse with an IOException today (found by these tests; not fixed), each with the start of what it does
    /// instead, as <see cref="Describe"/> words it. A listing that silently loses names shows as the InvalidDataException of
    /// <see cref="ListDirectory"/>.
    /// </summary>
    private static readonly Dictionary<string, (Damage Damage, string Today)> Bugs = new()
    {
        // FixupRecordBase.FromBytes trusts the update sequence count and offset.
        ["file record: update sequence count beyond the record"] = (new((o, r) => Raw(o, r.NonResident, b => Put16(b, 6, 0x400)), ReadNonResident),
            "ArgumentOutOfRangeException"),
        ["file record: update sequence array beyond the record"] = (new((o, r) => Raw(o, r.NonResident, b => Put16(b, 4, 0x3FF0)), ReadNonResident),
            "ArgumentOutOfRangeException"),
        ["file record: first attribute beyond the record"] = (new((o, r) => o.EditRecord(r.NonResident, b => Put16(b, 0x14, 0x3FF8)), ReadNonResident),
            "ArgumentOutOfRangeException"),
        ["attribute: length beyond the record"] = (new((o, r) => o.EditRecord(r.NonResident, b => Put32(b, First(b, 0x10).Offset + 4, 0x10000)), ReadNonResident),
            "ArgumentOutOfRangeException"),
        ["mapping pairs: length field of 9 bytes"] = (new((o, r) => o.EditRecord(r.NonResident, b => b[NtfsImageOverlay.RunsOffset(b, First(b, 0x80))] = 0x19), ReadNonResident),
            "ArgumentOutOfRangeException: LCN must be >= 0"),
        ["non-resident: data size beyond the allocation"] = (new((o, r) => o.EditRecord(r.NonResident, b => Put64(b, First(b, 0x80).Offset + 0x30, 1L << 40)), ReadNonResident),
            "OverflowException"),
        // FileNameRecord.ReadFrom slices the name past the value.
        ["$FILE_NAME: name longer than its attribute"] = (new((o, r) => o.EditRecord(r.NonResident, b => b[NtfsImageOverlay.ValueOffset(b, First(b, 0x30)) + 0x40] = 0xFF),
            fs => fs.GetHardLinkCount(NtfsTestVolume.NonResident)), "ArgumentOutOfRangeException"),
        ["index entry: key longer than the entry"] = (new((o, r) => o.EditIndexBuffer(r.IndexBuffer, b => Put16(b, FirstEntry(b) + 10, 0x7FF0)), ListDirectory),
            "ArgumentOutOfRangeException"),
        // IndexNode reads entries while the position is below the header's total size, so a first-entry offset beyond it gives no entries.
        ["index buffer: entries beyond the buffer"] = (new((o, r) => o.EditIndexBuffer(r.IndexBuffer, b => Put32(b, 0x18, 0x10000)), ListDirectory),
            "InvalidDataException: The directory listed"),
        ["index root: entries beyond the attribute"] = (new((o, r) => o.EditRecord(r.Directory, b => Put32(b, NtfsImageOverlay.ValueOffset(b, Index(b)) + 0x10, 0x10000)),
            ListDirectory), "InvalidDataException: The directory listed 0 of"),
    };

    public static IEnumerable<object[]> RefusedCases => Refused.Keys.Select(k => new object[] { k });

    public static IEnumerable<object[]> ToleratedCases => Tolerated.Keys.Select(k => new object[] { k });

    public static IEnumerable<object[]> BugCases => Bugs.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(RefusedCases))]
    public async Task DamageIsRefusedWithAnIOException(string damage)
    {
        var exception = await Apply(Refused[damage], damage);
        Assert.True(exception is IOException, $"{damage}: expected an IOException, got {Describe(exception)}");
    }

    [Theory]
    [MemberData(nameof(ToleratedCases))]
    public async Task DamageToFieldsTheReaderDoesNotNeedIsPassedOver(string damage)
    {
        var exception = await Apply(Tolerated[damage], damage);
        Assert.True(exception is null, $"{damage}: expected the data to read as written, got {Describe(exception)}");
    }

    /// <summary>
    /// Pins what the reader does today with the damage it does not refuse properly (see tools\dataset\README.md, "NTFS reader findings"). Not
    /// skipped, so a strict run has no skips; when a fix changes the outcome this fails: move the case to <see cref="Refused"/>.
    /// </summary>
    [Theory]
    [MemberData(nameof(BugCases))]
    public async Task KnownReaderBugsBehaveAsToday(string damage)
    {
        var exception = await Apply(Bugs[damage].Damage, damage);
        var today = Bugs[damage].Today;
        Assert.True(Describe(exception).StartsWith(today, StringComparison.Ordinal),
            $"{damage}: the reader used to give '{today}...', now {Describe(exception)}. If it is now refused with an IOException, move the case to Refused.");
    }

    /// <summary>The undamaged volume reads as written, so that every refusal above is the damage's doing.</summary>
    [Fact]
    public void TheUndamagedVolumeReads()
    {
        using var overlay = NtfsTestVolume.Overlay();
        using var fs = overlay.Mount();
        ReadNonResidentExactly(fs);
        ReadResident(fs);
        ListDirectory(fs);
        Assert.Equal(2, fs.GetHardLinkCount(NtfsTestVolume.NonResident));
        Assert.Equal(["side"], fs.GetAlternateDataStreams(NtfsTestVolume.WithStream).ToArray());
    }

    /// <summary>Writes the damage, then mounts and runs the access on a worker; returns what it threw (null for nothing). Fails on a hang.</summary>
    private static async Task<Exception?> Apply(Damage damage, string name)
    {
        using var overlay = NtfsTestVolume.Overlay();
        Records records;
        using (var reference = overlay.Mount())
        {
            records = new Records(
                NtfsImageOverlay.RecordOf(reference, NtfsTestVolume.Resident),
                NtfsImageOverlay.RecordOf(reference, NtfsTestVolume.NonResident),
                NtfsImageOverlay.RecordOf(reference, NtfsTestVolume.Directory),
                overlay.IndexBufferOffset(reference, NtfsTestVolume.Directory));
        }

        damage.Write(overlay, records);
        var run = Task.Run(() =>
        {
            using var fs = overlay.Mount();
            damage.Access(fs);
        });

        Assert.True(await Task.WhenAny(run, Task.Delay(Limit)) == run, $"{name}: no answer within {Limit.TotalSeconds} s (a loop?).");
        return run.Exception?.InnerException;
    }

    private static string Describe(Exception? exception) =>
        exception is null ? "none (the damage was read as valid)" : $"{exception.GetType().Name}: {exception.Message}";

    private static void ReadNonResident(NtfsFileSystem fs) => ReadAll(fs, NtfsTestVolume.NonResident);

    private static void ReadResident(NtfsFileSystem fs) => ReadAll(fs, NtfsTestVolume.Resident);

    private static void ReadNonResidentExactly(NtfsFileSystem fs)
    {
        if (!ReadAll(fs, NtfsTestVolume.NonResident).SequenceEqual(NtfsTestVolume.NonResidentContent))
        {
            throw new InvalidDataException($"{NtfsTestVolume.NonResident} does not read as written.");
        }
    }

    /// <summary>Lists the test directory and reads every file; losing names silently is an error too (InvalidDataException, not an IOException).</summary>
    private static void ListDirectory(NtfsFileSystem fs)
    {
        var entries = fs.GetFileSystemEntries(NtfsTestVolume.Directory).ToList();
        foreach (var path in entries)
        {
            ReadAll(fs, path);
        }

        if (entries.Count != NtfsTestVolume.DirectoryEntries)
        {
            throw new InvalidDataException($"The directory listed {entries.Count} of {NtfsTestVolume.DirectoryEntries} names.");
        }
    }

    private static byte[] ReadAll(NtfsFileSystem fs, string path)
    {
        using var stream = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
        var bytes = new byte[stream.Length];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = stream.Read(bytes, total, bytes.Length - total);
            if (read == 0)
            {
                throw new EndOfStreamException($"{path}: {total} of {bytes.Length} bytes.");
            }

            total += read;
        }

        return bytes;
    }

    /// <summary>Edits a record's stored bytes and writes them without touching the fixups (for damage to the fixup fields themselves).</summary>
    private static void Raw(NtfsImageOverlay overlay, long record, Action<byte[]> edit)
    {
        var bytes = overlay.ReadRecordRaw(record);
        edit(bytes);
        overlay.WriteRecordRaw(record, bytes);
    }

    private static RecordAttribute First(byte[] record, uint type) => NtfsImageOverlay.Attributes(record).First(a => a.Type == type && a.Name.Length == 0);

    private static RecordAttribute Index(byte[] record) => NtfsImageOverlay.Attributes(record).First(a => a.Type == 0x90 && a.Name == "$I30");

    private static int FirstEntry(byte[] buffer) => 0x18 + BitConverter.ToInt32(buffer, 0x18);

    /// <summary>Replaces the first run with one at cluster 0x7FFF (128 MiB at 4 KiB clusters, past the 64 MiB volume), same length.</summary>
    private static void RunBeyondVolume(byte[] record)
    {
        var data = First(record, 0x80);
        var runs = NtfsImageOverlay.RunsOffset(record, data);
        var clusters = NtfsImageOverlay.DecodeRuns(record, data.Offset).Sum(r => r.Clusters);
        Assert.True(clusters < 0x80 && data.Offset + data.Length - runs >= 5, "The test volume's file is not one short run.");
        record[runs] = 0x21;
        record[runs + 1] = (byte)clusters;
        record[runs + 2] = 0xFF;
        record[runs + 3] = 0x7F;
        record[runs + 4] = 0;
    }

    private static void Put16(byte[] bytes, int offset, int value) => BitConverter.GetBytes((ushort)value).CopyTo(bytes, offset);

    private static void Put32(byte[] bytes, int offset, int value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);

    private static void Put64(byte[] bytes, int offset, long value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
}
