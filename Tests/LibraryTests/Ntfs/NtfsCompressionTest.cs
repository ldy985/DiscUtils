//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.IO;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class NtfsCompressionTest
{
    private const int UnitSize = 64 * 1024; // 16 clusters of 4 KiB

    private const string FileName = "comp.bin";

    private static SparseMemoryStream FormatVolume()
    {
        var ms = new SparseMemoryStream(new SparseMemoryBuffer(4096), FileAccess.ReadWrite);
        var geometry = Geometry.FromCapacity(30 * 1024 * 1024);
        NtfsFileSystem.Format(ms, "", geometry, 0, geometry.TotalSectorsLong);
        return ms;
    }

    private static NtfsFileSystem CreateCompressedFile(Stream volume)
    {
        var ntfs = new NtfsFileSystem(volume);
        ntfs.OpenFile(FileName, FileMode.Create, FileAccess.ReadWrite).Dispose();
        ntfs.SetAttributes(FileName, FileAttributes.Compressed);
        return ntfs;
    }

    // Incompressible data
    private static byte[] RandomData(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    // Compressible, but every unit has distinct content so a shift between units is detectable.
    private static byte[] Pattern(int length, int seed)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)(((i + seed) / 100) % 7 + 'a' + (i / UnitSize) % 5);
        }

        return data;
    }

    private static void Write(NtfsFileSystem ntfs, long position, byte[] data, int offset, int count)
    {
        using var s = ntfs.OpenFile(FileName, FileMode.Open, FileAccess.ReadWrite);
        s.Position = position;
        s.Write(data, offset, count);
    }

    private static void AssertContent(Stream volume, byte[] expected)
    {
        var report = new StringWriter();
        var ok = new NtfsFileSystemChecker(volume).Check(report, ReportLevels.Errors);
        Assert.True(ok, report.ToString());

        var ntfs = new NtfsFileSystem(volume);
        Assert.True((ntfs.GetAttributes(FileName) & FileAttributes.Compressed) != 0);

        using var s = ntfs.OpenFile(FileName, FileMode.Open, FileAccess.Read);
        Assert.Equal(expected.Length, s.Length);

        var actual = new byte[expected.Length];
        var read = 0;
        while (read < actual.Length)
        {
            var n = s.Read(actual, read, actual.Length - read);
            Assert.NotEqual(0, n);
            read += n;
        }

        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                Assert.Fail($"Content mismatch at offset {i} (unit {i / UnitSize}): expected {expected[i]}, got {actual[i]}");
            }
        }
    }

    [Theory]
    [InlineData(UnitSize * 4)]
    [InlineData(UnitSize * 4 + 12345)]
    [InlineData(UnitSize - 4096)]
    [InlineData(UnitSize + 1)]
    public void WriteSingleCall(int length)
    {
        var volume = FormatVolume();
        var data = Pattern(length, 0);

        var ntfs = CreateCompressedFile(volume);
        Write(ntfs, 0, data, 0, data.Length);

        AssertContent(volume, data);
    }

    [Fact]
    public void WriteUnalignedChunks()
    {
        var volume = FormatVolume();
        var data = Pattern(UnitSize * 4 + 777, 3);

        var ntfs = CreateCompressedFile(volume);
        using (var s = ntfs.OpenFile(FileName, FileMode.Open, FileAccess.ReadWrite))
        {
            // Chunk sizes chosen to straddle cluster and compression unit boundaries.
            var chunkSizes = new[] { 1000, 4096, 30000, 65536, 70001, 3 };
            var pos = 0;
            var i = 0;
            while (pos < data.Length)
            {
                var n = Math.Min(chunkSizes[i++ % chunkSizes.Length], data.Length - pos);
                s.Write(data, pos, n);
                pos += n;
            }
        }

        AssertContent(volume, data);
    }

    [Fact]
    public void OverwritePartialUnits()
    {
        var volume = FormatVolume();
        var data = Pattern(UnitSize * 4, 0);

        var ntfs = CreateCompressedFile(volume);
        Write(ntfs, 0, data, 0, data.Length);

        // Unaligned overwrite spanning units 0..2
        var patch = Pattern(UnitSize + 9000, 50);
        var patchPos = UnitSize - 4000;
        Write(ntfs, patchPos, patch, 0, patch.Length);
        Array.Copy(patch, 0, data, patchPos, patch.Length);

        // Partial overwrite within unit 3
        var small = Pattern(5000, 99);
        Write(ntfs, UnitSize * 3 + 100, small, 0, small.Length);
        Array.Copy(small, 0, data, UnitSize * 3 + 100, small.Length);

        AssertContent(volume, data);
    }

    [Fact]
    public void OverwriteWholeUnitsWhileCached()
    {
        var volume = FormatVolume();
        var data = Pattern(UnitSize * 4, 0);

        var ntfs = CreateCompressedFile(volume);
        using (var s = ntfs.OpenFile(FileName, FileMode.Open, FileAccess.ReadWrite))
        {
            s.Write(data, 0, data.Length);

            // Load unit 1 into the decompression cache
            s.Position = UnitSize + 10;
            var tmp = new byte[100];
            Assert.Equal(tmp.Length, s.Read(tmp, 0, tmp.Length));

            // Aligned overwrite of units 1 and 2 with new content
            var replacement = Pattern(UnitSize * 2, 31);
            s.Position = UnitSize;
            s.Write(replacement, 0, replacement.Length);
            Array.Copy(replacement, 0, data, UnitSize, replacement.Length);

            // Reading through the same stream must not return stale cached data
            var check = new byte[UnitSize];
            s.Position = UnitSize;
            var read = 0;
            while (read < check.Length)
            {
                read += s.Read(check, read, check.Length - read);
            }

            Assert.Equal(replacement.AsSpan(0, UnitSize).ToArray(), check);

            // Unaligned overwrite into unit 1 must merge with the new content
            var small = Pattern(300, 7);
            s.Position = UnitSize + 5000;
            s.Write(small, 0, small.Length);
            Array.Copy(small, 0, data, UnitSize + 5000, small.Length);
        }

        AssertContent(volume, data);
    }

    [Fact]
    public void OverwriteUnitWithZeros()
    {
        var volume = FormatVolume();
        var data = Pattern(UnitSize * 4, 0);

        var ntfs = CreateCompressedFile(volume);
        Write(ntfs, 0, data, 0, data.Length);

        var zeros = new byte[UnitSize * 2];
        Write(ntfs, UnitSize, zeros, 0, zeros.Length);
        Array.Clear(data, UnitSize, zeros.Length);

        AssertContent(volume, data);
    }

    [Fact]
    public void ReleasesClustersForCompressedData()
    {
        var volume = FormatVolume();
        var data = Pattern(UnitSize * 8, 0);

        var ntfs = CreateCompressedFile(volume);
        var freeBefore = ntfs.AvailableSpace;
        Write(ntfs, 0, data, 0, data.Length);
        var used = freeBefore - ntfs.AvailableSpace;

        // Highly compressible data must occupy much less than its logical size.
        Assert.True(used < data.Length / 2, $"Compressed file used {used} bytes for {data.Length} bytes of data");

        AssertContent(volume, data);
    }
    [Fact]
    public void MixedCompressibleAndIncompressibleUnits()
    {
        var volume = FormatVolume();
        var data = Pattern(UnitSize * 5 + 3000, 0);
        // Units 1 and 3 incompressible, plus an incompressible run straddling units 3/4
        Array.Copy(RandomData(UnitSize, 1), 0, data, UnitSize, UnitSize);
        Array.Copy(RandomData(UnitSize + 20000, 2), 0, data, UnitSize * 3, UnitSize + 20000);

        var ntfs = CreateCompressedFile(volume);
        Write(ntfs, 0, data, 0, data.Length);
        AssertContent(volume, data);

        // Flip unit 1 to compressible (aligned) and unit 0 to incompressible (unaligned partial)
        ntfs = new NtfsFileSystem(volume);
        var compressible = Pattern(UnitSize, 77);
        Write(ntfs, UnitSize, compressible, 0, compressible.Length);
        Array.Copy(compressible, 0, data, UnitSize, compressible.Length);

        var noise = RandomData(UnitSize - 8000, 3);
        Write(ntfs, 5000, noise, 0, noise.Length);
        Array.Copy(noise, 0, data, 5000, noise.Length);

        // Partially patch the stored-uncompressed unit 3 with compressible data
        var patch = Pattern(10000, 5);
        Write(ntfs, UnitSize * 3 + 30000, patch, 0, patch.Length);
        Array.Copy(patch, 0, data, UnitSize * 3 + 30000, patch.Length);

        AssertContent(volume, data);
    }

    [Fact]
    public void ClearAcrossUnits()
    {
        var volume = FormatVolume();
        var data = Pattern(UnitSize * 5, 0);

        var ntfs = CreateCompressedFile(volume);
        Write(ntfs, 0, data, 0, data.Length);

        const int clearPos = UnitSize - 5000;
        const int clearLen = UnitSize * 2 + 10000;
        using (var s = ntfs.OpenFile(FileName, FileMode.Open, FileAccess.ReadWrite))
        {
            s.Position = clearPos;
            s.Clear(clearLen);
        }

        Array.Clear(data, clearPos, clearLen);

        AssertContent(volume, data);
    }
}
