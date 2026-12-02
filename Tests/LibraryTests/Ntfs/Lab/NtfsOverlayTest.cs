using System;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs.Lab;

/// <summary>
/// The in-memory overlay (<see cref="NtfsImageOverlay"/>): its fixups match the reader's and Windows', a resealed edit is read, and the same
/// edit without fixups is refused. On the volume DiscUtils formats in memory, and on a Windows-built lab image when the dataset is there.
/// </summary>
public class NtfsOverlayTest
{
    private const int StandardInformation = 0x10;
    private const int FileAttributesInValue = 0x20;

    [Fact]
    public void PatchStreamIsReadOnlyAndLeavesItsBaseAlone()
    {
        var bytes = NtfsTestVolume.Seeded(10000, 7);
        var original = (byte[])bytes.Clone();
        using var patch = new PatchStream(new MemoryStream(bytes, writable: false));
        Assert.False(patch.CanWrite);
        Assert.Throws<NotSupportedException>(() => patch.Write(new byte[1], 0, 1));

        patch.Patch(4095, [1, 2, 3]);
        var read = new byte[10];
        patch.Position = 4090;
        Assert.Equal(10, patch.Read(read, 0, 10));
        Assert.Equal(new byte[] { 1, 2, 3 }, read.Skip(5).Take(3).ToArray());
        Assert.Equal(original.Skip(4090).Take(5), read.Take(5));
        Assert.Equal(original, bytes);
        Assert.Equal(2, patch.PatchedGranules);
        Assert.Throws<ArgumentOutOfRangeException>(() => patch.Patch(9999, [1, 2]));
    }

    [Fact]
    public void FixupsRoundTripOnEveryRecordDiscUtilsWrote()
    {
        using var overlay = NtfsTestVolume.Overlay();
        AssertFixupsRoundTrip(overlay, 64);
    }

    [Fact]
    public void ResealedRecordEditIsReadAndTheUnsealedOneIsRefused()
    {
        foreach (var reseal in new[] { true, false })
        {
            using var overlay = NtfsTestVolume.Overlay();
            SetHidden(overlay, NtfsTestVolume.Resident, reseal);
            using var fs = overlay.Mount();
            if (reseal)
            {
                Assert.True((fs.GetFileStandardInformation(NtfsTestVolume.Resident).FileAttributes & FileAttributes.Hidden) != 0);
            }
            else
            {
                Assert.ThrowsAny<IOException>(() => fs.GetFileStandardInformation(NtfsTestVolume.Resident));
            }
        }
    }

    [Fact]
    public void EditsOfMirroredRecordsReachTheMirror()
    {
        using var overlay = NtfsTestVolume.Overlay();
        Assert.True(overlay.MirrorRecords >= 4);
        for (var record = 0; record < overlay.MirrorRecords; record++)
        {
            overlay.EditRecord(record, _ => { });
            Assert.Equal(overlay.ReadRecordRaw(record), overlay.Read(overlay.MirrorCluster * overlay.ClusterSize + record * overlay.RecordSize, overlay.RecordSize));
        }

        // Only the sequence numbers changed: the volume still mounts and lists.
        using var fs = overlay.Mount();
        Assert.Contains(NtfsTestVolume.Resident, fs.GetFiles(string.Empty).Select(f => f.TrimStart('\\')));
    }

    [Fact]
    public void ResealedIndexBufferEditIsReadAndTheUnsealedOneIsRefused()
    {
        foreach (var reseal in new[] { true, false })
        {
            using var overlay = NtfsTestVolume.Overlay();
            long offset;
            using (var reference = overlay.Mount())
            {
                offset = overlay.IndexBufferOffset(reference, NtfsTestVolume.Directory);
            }

            string? renamed = null;
            overlay.EditIndexBuffer(offset, buffer =>
            {
                // The buffer's first entry, a long name: entries start at 0x18 + the node header's entries offset; the key (a $FILE_NAME
                // value) at +0x10 has the name length at +0x40 and the name at +0x42. 'f' becomes 'F', which collates the same, so the index
                // stays in order.
                var entry = 0x18 + BitConverter.ToInt32(buffer, 0x18);
                var name = entry + 0x10 + 0x42;
                Assert.Equal((byte)'f', buffer[name]);
                buffer[name] = (byte)'F';
                renamed = Encoding.Unicode.GetString(buffer, name, buffer[entry + 0x10 + 0x40] * 2);
            }, reseal);

            using var fs = overlay.Mount();
            if (reseal)
            {
                Assert.Contains(renamed!, fs.GetFileSystemEntries(NtfsTestVolume.Directory).Select(p => p.Substring(p.LastIndexOf('\\') + 1)));
            }
            else
            {
                Assert.ThrowsAny<IOException>(() => fs.GetFileSystemEntries(NtfsTestVolume.Directory).ToList());
            }
        }
    }

    /// <summary>
    /// The overlay's fixups against records Windows wrote, from the crashed volumes checked in for the journal tests (512-byte, 4 KiB and
    /// 64 KiB clusters; 4096-byte sectors): undone and applied again with the same number, they are unchanged. Needs no dataset.
    /// </summary>
    [Theory]
    [InlineData("s512")]
    [InlineData("x4k-a")]
    [InlineData("s64k")]
    [InlineData("s4kn")]
    public void FixupsRoundTripOnWindowsJournalSamples(string sample)
    {
        using var overlay = NtfsImageOverlay.Create(Journal.NtfsJournalWindowsSampleTest.LoadVolume(sample), ownsVolume: true);
        AssertFixupsRoundTrip(overlay, 64);
    }

    /// <summary>The overlay's fixups against records and index buffers Windows wrote: undone and applied again with the same number, they are unchanged.</summary>
    [NtfsFixtures.FixtureFact("w2025-kitchen")]
    public void FixupsRoundTripOnAWindowsImage()
    {
        using var lab = LabVolume.Open(NtfsFixtures.Image("w2025-kitchen")!);
        using var overlay = NtfsImageOverlay.Create(lab.Volume);
        AssertFixupsRoundTrip(overlay, 4096);

        var offset = overlay.IndexBufferOffset(lab.FileSystem, @"largedir\many");
        var raw = overlay.Read(offset, overlay.IndexBufferSize);
        Assert.Equal("INDX", Encoding.ASCII.GetString(raw, 0, 4));
        var bytes = NtfsImageOverlay.Unprotect(raw);
        NtfsImageOverlay.Protect(bytes, BitConverter.ToUInt16(raw, BitConverter.ToUInt16(raw, 4)));
        Assert.Equal(raw, bytes);
    }

    [NtfsFixtures.FixtureFact("w2025-kitchen")]
    public void ResealedRecordEditOnAWindowsImage()
    {
        const string Path = @"plain\small.txt";
        foreach (var reseal in new[] { true, false })
        {
            using var lab = LabVolume.Open(NtfsFixtures.Image("w2025-kitchen")!);
            using var overlay = NtfsImageOverlay.Create(lab.Volume);
            SetHidden(overlay, Path, reseal);
            using var fs = overlay.Mount(NtfsJournalMode.Replay);
            if (reseal)
            {
                Assert.True((fs.GetFileStandardInformation(Path).FileAttributes & FileAttributes.Hidden) != 0);
            }
            else
            {
                Assert.ThrowsAny<IOException>(() => fs.GetFileStandardInformation(Path));
            }
        }
    }

    /// <summary>Sets the hidden bit in a file's $STANDARD_INFORMATION through the overlay.</summary>
    private static void SetHidden(NtfsImageOverlay overlay, string path, bool reseal)
    {
        long record;
        using (var reference = overlay.Mount())
        {
            record = NtfsImageOverlay.RecordOf(reference, path);
        }

        overlay.EditRecord(record, bytes =>
        {
            var si = NtfsImageOverlay.Attributes(bytes).First(a => a.Type == StandardInformation);
            bytes[NtfsImageOverlay.ValueOffset(bytes, si) + FileAttributesInValue] |= (byte)FileAttributes.Hidden;
        }, reseal);
    }

    private static void AssertFixupsRoundTrip(NtfsImageOverlay overlay, int records)
    {
        var checkedRecords = 0;
        for (var record = 0; record < records; record++)
        {
            byte[] raw;
            try
            {
                raw = overlay.ReadRecordRaw(record);
            }
            catch (InvalidOperationException)
            {
                break; // past the MFT
            }

            if (Encoding.ASCII.GetString(raw, 0, 4) != "FILE")
            {
                continue;
            }

            var bytes = NtfsImageOverlay.Unprotect(raw);
            NtfsImageOverlay.Protect(bytes, BitConverter.ToUInt16(raw, BitConverter.ToUInt16(raw, 4)));
            Assert.True(raw.SequenceEqual(bytes), $"Record {record} changed after its fixups were undone and applied again.");
            checkedRecords++;
        }

        Assert.True(checkedRecords >= 16, $"Only {checkedRecords} file records were checked.");
    }
}
