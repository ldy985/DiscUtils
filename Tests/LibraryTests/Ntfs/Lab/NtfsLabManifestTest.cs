using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DiscUtils.Core.WindowsSecurity.AccessControl;
using DiscUtils.Ntfs;
using Directory = System.IO.Directory;
using File = System.IO.File;
using Xunit.Abstractions;
using static LibraryTests.Dataset.DatasetCompare;
using static LibraryTests.Dataset.DatasetManifest;

namespace LibraryTests.Ntfs.Lab;

/// <summary>
/// Compares DiscUtils' NTFS reader with the manifests of the NTFS lab images (<c>tools\lab\New-NtfsLabFixture.ps1</c>): what Windows read
/// back from each volume after building it. Every value comes from the image's own manifest, so a rebuilt dataset passes as long as the reader
/// reads it as Windows does. Things the reader cannot do yet (an unsupported journal, EFS plaintext, case-sensitivity flags) are written to the
/// test output as limitations, not failures; everything else that differs is a failure.
/// </summary>
public class NtfsLabManifestTest
{
    private const string RecycleBin = "$RECYCLE.BIN";
    private const string WofStream = "WofCompressedData";

    private readonly ITestOutputHelper _output;

    public NtfsLabManifestTest(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// Every cleanly dismounted image, in full: names, kinds, lengths, content of every stream, attributes, times, file ids, link counts and
    /// hard-link names, 8.3 names, object ids, security descriptors, reparse data, extended attributes, the length the listing shows, and the
    /// allocated ranges of sparse files. The journal of a clean image needs no replay.
    /// </summary>
    [NtfsFixtures.FixtureFact]
    public void CleanImagesMatchWindows()
    {
        var failures = new List<string>();
        var images = 0;
        foreach (var (name, manifest) in NtfsFixtures.Dataset.Manifests("*.manifest.json"))
        {
            var scenario = Str(manifest, "scenario") ?? string.Empty;
            if (IsCutOff(scenario) || scenario == "readback")
            {
                continue;
            }

            var imagePath = Str(manifest, "image") is { } image ? NtfsFixtures.Dataset.TryPath(image) : NtfsFixtures.Image(name);
            if (!NtfsFixtures.Dataset.ImageExists(name, imagePath, failures))
            {
                continue;
            }

            images++;
            var differences = new List<string>();
            var limitations = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                using var lab = LabVolume.Open(imagePath);
                using var listed = LabVolume.Open(imagePath, listedLengths: true);
                if (lab.Journal is { Status: not (NtfsJournalStatus.Clean or NtfsJournalStatus.NothingToReplay) } journal)
                {
                    differences.Add($"{name}: a cleanly dismounted image has journal state {journal}");
                }

                Compare(name, lab.FileSystem, listed.FileSystem, Entries(manifest), differences, limitations);
            }
            catch (Exception ex)
            {
                differences.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
            }

            Report(name, manifest, differences, limitations);
            failures.AddRange(differences);
        }

        Assert.True(images > 0, $"No clean NTFS lab images listed in {NtfsFixtures.Root}.");
        Assert.True(failures.Count == 0, $"{failures.Count} difference(s):{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(40))}");
    }

    /// <summary>
    /// Copies taken while the volume was mounted, against Windows' own replay of the same copy (<c>&lt;copy&gt;-readback.manifest.json</c>):
    /// opened read-only, the reader replays the journal in memory and must show what Windows recovered, in every field the manifest records.
    /// A journal the reader cannot replay is a limitation (reported, the copy not compared).
    /// </summary>
    [NtfsFixtures.FixtureFact]
    public void CutOffCopiesMatchWindowsOwnReplay()
    {
        var failures = new List<string>();
        foreach (var (name, manifest) in NtfsFixtures.Dataset.Manifests("*-readback.manifest.json"))
        {
            if (Str(manifest, "scenario") != "readback")
            {
                continue;
            }

            var copy = name.Substring(0, name.Length - "-readback".Length);
            var imagePath = NtfsFixtures.Image(copy);
            if (!NtfsFixtures.Dataset.ImageExists(name, imagePath, failures))
            {
                continue;
            }

            var differences = new List<string>();
            var limitations = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                using var lab = LabVolume.Open(imagePath);
                using var listed = LabVolume.Open(imagePath, listedLengths: true);
                var journal = lab.Journal!;
                _output.WriteLine($"{copy}: journal {journal}");
                if (journal.Status == NtfsJournalStatus.Unsupported)
                {
                    limitations.Add($"journal not replayed: {journal.Detail}");
                }
                else
                {
                    Compare(name, lab.FileSystem, listed.FileSystem, Entries(manifest), differences, limitations);
                }
            }
            catch (Exception ex)
            {
                differences.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
            }

            Report(name, manifest, differences, limitations);
            failures.AddRange(differences);
        }

        Assert.True(failures.Count == 0, $"{failures.Count} difference(s):{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(40))}");
    }

    /// <summary>
    /// The cut-off copies without replay: the journal analysis and the open modes must agree (a read-only open that refuses replay throws exactly
    /// when the journal needs one), and the volume must open and list without replay (what the reader did before it had journal support).
    /// </summary>
    [NtfsFixtures.FixtureFact]
    public void CutOffCopiesOpenAsTheirJournalSays()
    {
        var failures = new List<string>();
        foreach (var (name, manifest) in NtfsFixtures.Dataset.Manifests("*.manifest.json"))
        {
            if (!IsCutOff(Str(manifest, "scenario") ?? string.Empty))
            {
                continue;
            }

            var imagePath = NtfsFixtures.Image(name);
            if (!NtfsFixtures.Dataset.ImageExists(name, imagePath, failures))
            {
                continue;
            }

            try
            {
                NtfsJournalInfo analysis;
                using (var lab = LabVolume.Open(imagePath, NtfsJournalMode.Ignore))
                {
                    analysis = NtfsJournal.Analyze(lab.Volume);
                    var listed = Walk(lab.FileSystem, name, failures).Count;
                    _output.WriteLine($"{name}: journal {analysis}; {listed} entries listed without replay");
                }

                var refused = false;
                try
                {
                    using var refuse = LabVolume.Open(imagePath, NtfsJournalMode.Refuse);
                }
                catch (IOException)
                {
                    refused = true;
                }

                // A copy whose journal has nothing to redo tests no replay (the copy came after a checkpoint): rebuild it.
                if (analysis.Status is NtfsJournalStatus.Clean or NtfsJournalStatus.NothingToReplay)
                {
                    failures.Add($"{name}: the cut-off copy's journal is {analysis.Status}, so it tests no replay; rebuild the image");
                }

                var expectRefusal = analysis.Status is NtfsJournalStatus.NeedsReplay or NtfsJournalStatus.Unsupported;
                if (refused != expectRefusal)
                {
                    failures.Add($"{name}: journal {analysis.Status}, but a read-only open refusing replay {(refused ? "threw" : "opened")}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Assert.True(failures.Count == 0, $"{failures.Count} difference(s):{Environment.NewLine}{string.Join(Environment.NewLine, failures.Take(40))}");
    }

    /// <summary>
    /// The comparison itself, without a dataset: a volume DiscUtils writes in memory against a manifest made from what was written (names,
    /// lengths, SHA-256 of the data and of a named stream, both names of a hard-linked file). It must find nothing; and with one hash, one length,
    /// one stream and one name changed in the manifest it must find each of them.
    /// </summary>
    [Fact]
    public void TheComparisonFindsExactlyWhatDiffers()
    {
        var image = new MemoryStream();
        image.SetLength(32L << 20);
        var big = NtfsTestVolume.Seeded(200000, 11);
        var side = NtfsTestVolume.Seeded(5000, 12);
        var small = System.Text.Encoding.ASCII.GetBytes("small resident file");
        using (var fs = NtfsFileSystem.Format(image, "compare", DiscUtils.Geometry.FromCapacity(image.Length), 0, image.Length / 512))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Disabled;
            Write(fs, "a.txt", small);
            Write(fs, "big.bin", big);
            Write(fs, "s.bin", small);
            Write(fs, "s.bin:side", side);
            fs.CreateDirectory("d");
            Write(fs, @"d\inner.txt", small);
            fs.CreateHardLink("big.bin", "big-link.bin");
        }

        Dictionary<string, object?> File(string path, byte[] data, params object?[] more)
        {
            var entry = new Dictionary<string, object?> { ["path"] = path, ["directory"] = false, ["length"] = (long)data.Length, ["sha256"] = Sha(data),
                ["listedLength"] = (long)data.Length, ["linkCount"] = 1L, ["streams"] = new List<object?>() };
            for (var i = 0; i + 1 < more.Length; i += 2)
            {
                entry[(string)more[i]!] = more[i + 1];
            }

            return entry;
        }

        List<Dictionary<string, object?>> Manifest() =>
        [
            File("a.txt", small),
            File("big.bin", big, "linkCount", 2L, "hardLinks", new List<object?> { @"\big.bin", @"\big-link.bin" }),
            File("big-link.bin", big, "linkCount", 2L, "hardLinks", new List<object?> { @"\big.bin", @"\big-link.bin" }),
            File("s.bin", small, "streams", new List<object?> { new Dictionary<string, object?> { ["name"] = "side", ["length"] = (long)side.Length, ["sha256"] = Sha(side) } }),
            new Dictionary<string, object?> { ["path"] = "d", ["directory"] = true, ["linkCount"] = 1L, ["streams"] = new List<object?>() },
            File(@"d\inner.txt", small),
        ];

        var bytes = image.ToArray();
        using var fs1 = OpenInMemory(bytes, listedLengths: false);
        using var fs2 = OpenInMemory(bytes, listedLengths: true);

        var failures = new List<string>();
        var limitations = new SortedSet<string>(StringComparer.Ordinal);
        Compare("compare", fs1, fs2, Manifest(), failures, limitations);
        Assert.True(failures.Count == 0 && limitations.Count == 0, string.Join(Environment.NewLine, failures.Concat(limitations)));

        var changed = Manifest();
        changed[0]["sha256"] = new string('0', 64);
        changed[1]["length"] = 1L;
        ((Dictionary<string, object?>)((List<object?>)changed[3]["streams"]!)[0]!)["name"] = "other";
        changed[5]["path"] = @"d\renamed.txt";
        Compare("compare", fs1, fs2, changed, failures, limitations);
        Assert.Contains(failures, f => f.Contains("'a.txt' content differs"));
        Assert.Contains(failures, f => f.Contains("'big.bin' length 200000, Windows 1"));
        Assert.Contains(failures, f => f.Contains("'s.bin' named streams [side], Windows [other]"));
        Assert.Contains(failures, f => f.Contains(@"'d\renamed.txt' is missing"));
        Assert.Contains(failures, f => f.Contains(@"'d\inner.txt' is not in the Windows manifest"));
    }

    private static NtfsFileSystem OpenInMemory(byte[] image, bool listedLengths)
    {
        var fs = new NtfsFileSystem(new MemoryStream(image, writable: false));
        fs.NtfsOptions.HideHiddenFiles = false;
        fs.NtfsOptions.HideSystemFiles = false;
        fs.NtfsOptions.FileLengthFromDirectoryEntries = listedLengths;
        return fs;
    }

    private static void Write(NtfsFileSystem fs, string path, byte[] bytes)
    {
        using var file = fs.OpenFile(path, FileMode.Create, FileAccess.Write);
        file.Write(bytes, 0, bytes.Length);
    }

    private static string Sha(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return Hex(sha.ComputeHash(bytes), 0, 32);
    }

    private void Report(string name, Dictionary<string, object?> manifest, List<string> differences, SortedSet<string> limitations)
    {
        _output.WriteLine($"{name} ({Str(manifest, "builtOn")}, ntfs.sys {Str(manifest, "ntfsDriver")}): {Entries(manifest).Count} entries, {differences.Count} difference(s)");
        foreach (var difference in differences.Take(5))
        {
            _output.WriteLine($"    {difference}");
        }

        foreach (var limitation in limitations)
        {
            _output.WriteLine($"    limitation: {limitation}");
        }
    }

    private static bool IsCutOff(string scenario) => scenario.StartsWith("dirty", StringComparison.Ordinal);

    private static void Compare(string image, NtfsFileSystem fs, NtfsFileSystem listedFs, List<Dictionary<string, object?>> entries, List<string> failures,
        SortedSet<string> limitations)
    {
        var found = Walk(fs, image, failures);
        var expectedPaths = new HashSet<string>(entries.Select(e => Str(e, "path")!), StringComparer.Ordinal);
        var caseSensitive = new HashSet<string>(entries.Where(e => Bool(e, "directory") && Bool(e, "caseSensitive")).Select(e => Str(e, "path")!), StringComparer.Ordinal);

        foreach (var extra in found.Keys.Where(p => !expectedPaths.Contains(p) && !p.StartsWith(RecycleBin, StringComparison.OrdinalIgnoreCase)).Take(10))
        {
            failures.Add($"{image}: '{extra}' is not in the Windows manifest");
        }

        // File ids of every listed name, for the hard-link comparison.
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var path in found.Keys)
        {
            try
            {
                ids[path] = fs.GetFileId(path);
            }
            catch (Exception ex)
            {
                failures.Add($"{image}: '{path}' file id: {ex.GetType().Name}: {ex.Message}");
            }
        }

        foreach (var entry in entries)
        {
            var path = Str(entry, "path")!;
            var directory = Bool(entry, "directory");
            if (!found.TryGetValue(path, out var isDirectory))
            {
                failures.Add($"{image}: '{path}' is missing from the listing");
                continue;
            }

            if (isDirectory != directory)
            {
                failures.Add($"{image}: '{path}' is a {(isDirectory ? "directory" : "file")}, Windows says otherwise");
                continue;
            }

            var differences = new List<string>();
            try
            {
                CompareEntry(image, fs, listedFs, entry, path, directory, ids, differences, limitations);
            }
            catch (Exception ex)
            {
                differences.Add($"{image}: '{path}': {ex.GetType().Name}: {ex.Message}");
            }

            // The reader looks names up without regard to case, so in a case-sensitive directory names that differ only by case resolve to
            // one of them: a known limitation, reported with its first difference.
            var parent = path.Contains('\\') ? path.Substring(0, path.LastIndexOf('\\')) : string.Empty;
            if (differences.Count > 0 && caseSensitive.Contains(parent))
            {
                limitations.Add($"names differing only by case in a case-sensitive directory are not told apart ({differences[0]})");
            }
            else
            {
                failures.AddRange(differences);
            }
        }
    }

    private static void CompareEntry(string image, NtfsFileSystem fs, NtfsFileSystem listedFs, Dictionary<string, object?> entry, string path, bool directory,
        Dictionary<string, long> ids, List<string> failures, SortedSet<string> limitations)
    {
        var label = $"{image}: '{path}'";
        var attributes = (uint)Num(entry, "attributes");
        var readerAttributes = (uint)fs.GetAttributes(path);
        if (entry.ContainsKey("attributes") && (readerAttributes & ~NormalAttribute) != (attributes & ~NormalAttribute))
        {
            failures.Add($"{label} attributes 0x{readerAttributes:X}, Windows 0x{attributes:X}");
        }

        // "attributes" is what the listing shows (the directory entry's copy), "basicAttributes" the file's own (standard information).
        var info = fs.GetFileStandardInformation(path);
        if (entry.ContainsKey("basicAttributes") && ((uint)info.FileAttributes & ~NormalAttribute) != ((uint)Num(entry, "basicAttributes") & ~NormalAttribute))
        {
            failures.Add($"{label} standard information attributes 0x{(uint)info.FileAttributes:X}, Windows 0x{(uint)Num(entry, "basicAttributes"):X}");
        }

        foreach (var (field, time) in new[] { ("created", info.CreationTime), ("modified", info.LastWriteTime), ("changed", info.ChangeTime) })
        {
            if (entry.ContainsKey(field) && time.ToFileTimeUtc() != Num(entry, field))
            {
                failures.Add($"{label} {field} {time:O}, Windows {DateTime.FromFileTimeUtc(Num(entry, field)):O}");
            }
        }

        if (Str(entry, "fileId") is { } fileId && ids.TryGetValue(path, out var id)
            && (ulong)id != ulong.Parse(fileId.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture))
        {
            failures.Add($"{label} file id 0x{id:X16}, Windows {fileId}");
        }

        if (entry.ContainsKey("linkCount") && fs.GetHardLinkCount(path) != Num(entry, "linkCount"))
        {
            failures.Add($"{label} link count {fs.GetHardLinkCount(path)}, Windows {Num(entry, "linkCount")}");
        }

        if (entry.TryGetValue("hardLinks", out var links) && links is List<object?> linkList && ids.TryGetValue(path, out var linkId))
        {
            var windows = linkList.OfType<string>().Select(l => l.TrimStart('\\')).OrderBy(l => l, StringComparer.Ordinal).ToList();
            var reader = ids.Where(p => p.Value == linkId).Select(p => p.Key).OrderBy(l => l, StringComparer.Ordinal).ToList();
            if (!reader.SequenceEqual(windows, StringComparer.Ordinal))
            {
                failures.Add($"{label} names [{string.Join(", ", reader.Take(5))}{(reader.Count > 5 ? ", ..." : "")}] ({reader.Count}), Windows {windows.Count}");
            }
        }

        CompareShortName(label, fs, entry, path, failures);
        CompareObjectId(label, fs, entry, path, failures);

        if (entry.TryGetValue("security", out var security) && security is Dictionary<string, object?> descriptor && Str(descriptor, "sddl") is { } sddl)
        {
            var readerSddl = Sddl(fs.GetSecurity(path));
            if (readerSddl != sddl)
            {
                failures.Add($"{label} security '{readerSddl}', Windows '{sddl}'");
            }
        }

        var surrogate = CompareReparse(label, fs, entry, path, attributes, failures);
        CompareExtendedAttributes(label, fs, entry, path, failures);

        var encrypted = (attributes & EncryptedAttribute) != 0;
        if (!surrogate)
        {
            var windowsStreams = entry.TryGetValue("streams", out var s) && s is List<object?> list ? list.OfType<Dictionary<string, object?>>().ToList() : [];
            var readerStreams = fs.GetAlternateDataStreams(path).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var windowsNames = windowsStreams.Select(w => Str(w, "name")!).OrderBy(n => n, StringComparer.Ordinal).ToList();
            if ((attributes & ReparseAttribute) != 0 && Str((Dictionary<string, object?>)entry["reparse"]!, "tag") == "0x80000017"
                && readerStreams.Remove(WofStream) && !windowsNames.Contains(WofStream))
            {
                limitations.Add($"WOF-compressed files list their {WofStream} stream, which Windows hides");
            }
            if (!readerStreams.SequenceEqual(windowsNames, StringComparer.Ordinal))
            {
                failures.Add($"{label} named streams [{string.Join(", ", readerStreams)}], Windows [{string.Join(", ", windowsNames)}]");
            }

            foreach (var stream in windowsStreams.Where(w => readerStreams.Contains(Str(w, "name")!)))
            {
                CompareContent(label + ":" + Str(stream, "name"), fs, path + ":" + Str(stream, "name"), Num(stream, "length"), Str(stream, "sha256"), encrypted, failures,
                    limitations);
            }
        }

        if (directory)
        {
            if (entry.TryGetValue("caseSensitive", out var caseSensitive) && caseSensitive is true)
            {
                limitations.Add("the case-sensitivity flag of a directory is not readable through the reader (only that names differing by case resolve to their own content)");
            }

            return;
        }

        if (surrogate || Str(entry, "sha256") is not { } sha256)
        {
            return;
        }

        var length = Num(entry, "length");
        if (fs.GetFileLength(path) != length)
        {
            failures.Add($"{label} length {fs.GetFileLength(path)}, Windows {length}");
        }

        CompareContent(label, fs, path, length, sha256, encrypted, failures, limitations);

        if (entry.ContainsKey("listedLength") && listedFs.GetFileLength(path) != Num(entry, "listedLength"))
        {
            failures.Add($"{label} listed length {listedFs.GetFileLength(path)}, Windows {Num(entry, "listedLength")}");
        }

        if (entry.TryGetValue("allocatedRanges", out var ranges) && ranges is List<object?> windowsRanges && (attributes & SparseAttribute) != 0
            && (attributes & (CompressedAttribute | EncryptedAttribute)) == 0)
        {
            var windows = windowsRanges.OfType<List<object?>>().Select(r => ((long)r[0]!, (long)r[1]!)).ToList();
            using var file = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
            var reader = Merge(file.Extents.Select(e => (e.Start, Math.Min(e.Length, length - e.Start))).Where(e => e.Item2 > 0));
            if (!reader.SequenceEqual(windows))
            {
                failures.Add($"{label} allocated ranges [{Ranges(reader)}], Windows [{Ranges(windows)}]");
            }
        }
    }

    private static void CompareContent(string label, NtfsFileSystem fs, string path, long length, string? sha256, bool encrypted, List<string> failures,
        SortedSet<string> limitations)
    {
        using var stream = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
        if (stream.Length != length)
        {
            failures.Add($"{label} stream length {stream.Length}, Windows {length}");
            return;
        }

        if (Sha256Matches(stream, sha256))
        {
            return;
        }

        if (encrypted && length > 0)
        {
            // The manifest holds the plaintext Windows decrypts for the user; the reader gives the stored ciphertext.
            limitations.Add("EFS-encrypted data is returned as stored (ciphertext), not refused");
            return;
        }

        failures.Add($"{label} content differs from Windows");
    }

    private static void CompareShortName(string label, NtfsFileSystem fs, Dictionary<string, object?> entry, string path, List<string> failures)
    {
        var name = path.Substring(path.LastIndexOf('\\') + 1);
        var reader = fs.GetShortName(path);
        var windows = Str(entry, "shortName");
        if (windows is null || windows.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            // No 8.3 name of its own: the long name is valid as one (in any case), or the volume made none.
            if (reader is not null && !reader.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"{label} 8.3 name '{reader}', Windows none");
            }
        }
        else if (reader != windows)
        {
            failures.Add($"{label} 8.3 name '{reader ?? "(none)"}', Windows '{windows}'");
        }
    }

    private static void CompareObjectId(string label, NtfsFileSystem fs, Dictionary<string, object?> entry, string path, List<string> failures)
    {
        // The builder writes "objectId": null for a file without one; a manifest without the key says nothing about object ids.
        if (!entry.TryGetValue("objectId", out var o))
        {
            return;
        }

        var stored = ReadAttribute(fs, path, AttributeType.ObjectId);
        if (o is not Dictionary<string, object?> objectId)
        {
            if (stored is not null)
            {
                failures.Add($"{label} has an object id ({Hex(stored, 0, 16)}) that Windows did not report");
            }

            return;
        }

        if (stored is null)
        {
            failures.Add($"{label} object id missing, Windows {Str(objectId, "id")}");
            return;
        }

        var fields = new[] { "id", "birthVolumeId", "birthObjectId", "domainId" };
        for (var i = 0; i < fields.Length && 16 * (i + 1) <= stored.Length; i++)
        {
            if (!string.Equals(Hex(stored, 16 * i, 16), Str(objectId, fields[i]), StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"{label} object id {fields[i]} {Hex(stored, 16 * i, 16)}, Windows {Str(objectId, fields[i])}");
            }
        }
    }

    /// <summary>Compares the reparse point; returns whether it is a name surrogate (a link, whose content Windows does not read).</summary>
    private static bool CompareReparse(string label, NtfsFileSystem fs, Dictionary<string, object?> entry, string path, uint attributes, List<string> failures)
    {
        var point = fs.GetReparsePoint(path);
        if (!(entry.TryGetValue("reparse", out var r) && r is Dictionary<string, object?> reparse))
        {
            if (point is not null)
            {
                failures.Add($"{label} has a reparse point (0x{point.Tag:X8}) that Windows did not list");
            }

            return false;
        }

        var tag = uint.Parse(Str(reparse, "tag")!.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (point is null || (uint)point.Tag != tag)
        {
            failures.Add($"{label} reparse tag {(point is null ? "missing" : $"0x{(uint)point.Tag:X8}")}, Windows 0x{tag:X8}");
            return (tag & NameSurrogateTag) != 0;
        }

        var content = point.Content ?? [];
        if (Str(reparse, "substituteName") is { } substitute)
        {
            // Junction: names after 8 bytes of offsets; symbolic link: after 12 (offsets and flags).
            var names = tag == 0xA000000C ? 12 : 8;
            string Name(int at) => content.Length < at + 4
                ? "(short)"
                : System.Text.Encoding.Unicode.GetString(content, names + BitConverter.ToUInt16(content, at), BitConverter.ToUInt16(content, at + 2));
            if (Name(0) != substitute || Name(4) != Str(reparse, "printName"))
            {
                failures.Add($"{label} reparse names '{Name(0)}' / '{Name(4)}', Windows '{substitute}' / '{Str(reparse, "printName")}'");
            }
        }
        else if (Str(reparse, "data") is { } data && data.Length >= 16
                 && !string.Equals(Hex(content, 0, content.Length), data.Substring(16), StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"{label} reparse data differs from Windows");
        }

        return (tag & NameSurrogateTag) != 0;
    }

    /// <summary>
    /// Extended attributes, read from the raw $EA attribute (the reader has no API for them): name, flags, length and SHA-256 of each value.
    /// </summary>
    private static void CompareExtendedAttributes(string label, NtfsFileSystem fs, Dictionary<string, object?> entry, string path, List<string> failures)
    {
        var windows = (entry.TryGetValue("ea", out var e) && e is List<object?> list ? list.OfType<Dictionary<string, object?>>() : [])
            .Select(a => $"{Str(a, "name")!.ToUpperInvariant()}:{Num(a, "flags")}:{Num(a, "length")}:{Str(a, "sha256")!.ToUpperInvariant()}")
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();
        var stored = ReadAttribute(fs, path, AttributeType.ExtendedAttributes);
        var reader = new List<string>();
        for (var position = 0; stored is not null && position + 8 <= stored.Length;)
        {
            var next = BitConverter.ToInt32(stored, position);
            int nameLength = stored[position + 5], valueLength = BitConverter.ToUInt16(stored, position + 6);
            var name = System.Text.Encoding.ASCII.GetString(stored, position + 8, nameLength);
            var value = new byte[valueLength];
            Array.Copy(stored, position + 8 + nameLength + 1, value, 0, valueLength);
            using var sha = SHA256.Create();
            reader.Add($"{name.ToUpperInvariant()}:{stored[position + 4]}:{valueLength}:{Hex(sha.ComputeHash(value), 0, 32)}");
            if (next <= 0)
            {
                break;
            }

            position += next;
        }

        reader.Sort(StringComparer.Ordinal);
        if (!reader.SequenceEqual(windows, StringComparer.Ordinal))
        {
            failures.Add($"{label} extended attributes [{string.Join(", ", reader.Select(a => a.Substring(0, a.LastIndexOf(':'))))}], Windows [{string.Join(", ", windows.Select(a => a.Substring(0, a.LastIndexOf(':'))))}]");
        }
    }

    /// <summary>The unnamed attribute of a type as stored, or null when the file has none.</summary>
    private static byte[]? ReadAttribute(NtfsFileSystem fs, string path, AttributeType type)
    {
#pragma warning disable CS0618 // OpenRawStream is the only way to an attribute that is not a data stream
        using var stream = fs.OpenRawStream(path, type, null, FileAccess.Read);
#pragma warning restore CS0618
        if (stream is null)
        {
            return null;
        }

        var bytes = new byte[stream.Length];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = stream.Read(bytes, total, bytes.Length - total);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return bytes;
    }

    /// <summary>
    /// Owner, group and DACL as SDDL, formatted by .NET's own descriptor class from the reader's binary form, as the builder formatted Windows'
    /// (so that only the descriptor, not two SDDL writers, is compared). DiscUtils' own SDDL writer where .NET's is not available.
    /// </summary>
    private static string? Sddl(RawSecurityDescriptor? descriptor)
    {
        if (descriptor is null)
        {
            return null;
        }

        try
        {
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            return new System.Security.AccessControl.RawSecurityDescriptor(bytes, 0).GetSddlForm(
                System.Security.AccessControl.AccessControlSections.Owner | System.Security.AccessControl.AccessControlSections.Group
                | System.Security.AccessControl.AccessControlSections.Access);
        }
        catch (PlatformNotSupportedException)
        {
            return descriptor.GetSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
        }
    }

    private static List<(long Start, long Length)> Merge(IEnumerable<(long Start, long Length)> extents)
    {
        var merged = new List<(long Start, long Length)>();
        foreach (var (start, length) in extents.OrderBy(e => e.Start))
        {
            if (merged.Count > 0 && merged[merged.Count - 1].Start + merged[merged.Count - 1].Length == start)
            {
                merged[merged.Count - 1] = (merged[merged.Count - 1].Start, merged[merged.Count - 1].Length + length);
            }
            else
            {
                merged.Add((start, length));
            }
        }

        return merged;
    }

    private static string Ranges(List<(long Start, long Length)> ranges) =>
        string.Join(" ", ranges.Take(4).Select(r => $"{r.Start}+{r.Length}")) + (ranges.Count > 4 ? $" ... ({ranges.Count})" : string.Empty);

    private static string Hex(byte[] bytes, int offset, int length) => BitConverter.ToString(bytes, offset, length).Replace("-", string.Empty);
}
