using System;
using System.IO;
using DiscUtils.Ntfs;
using LibraryTests.Dataset;

namespace LibraryTests.Ntfs.Lab;

/// <summary>The NTFS lab dataset (<see cref="NtfsDataset.Ntfs"/>, variables <c>NTFS_*</c>; see <c>tools\dataset\README.md</c>).</summary>
internal static class NtfsFixtures
{
    public static Dataset.Dataset Dataset => NtfsDataset.Ntfs;

    public static string? Root => Dataset.Root;

    public static string Path(string relativePath) => Dataset.Path(relativePath);

    /// <summary>The listed image of that name (any disk format), or null.</summary>
    public static string? Image(string name) => Dataset.Image(name);

    /// <summary>
    /// A test of the NTFS dataset: skipped when there is no dataset folder and, when an image is given (its name without extension), when the
    /// dataset's list does not name it. A listed image that is missing fails the test.
    /// </summary>
    public sealed class FixtureFactAttribute : FactAttribute
    {
        public FixtureFactAttribute(string? image = null) => Skip = NtfsDataset.Ntfs.SkipReason(image);
    }
}

/// <summary>An image of the NTFS dataset opened as a file system: the image (<see cref="DatasetImage"/>), the volume stream and the file system, disposed together.</summary>
internal sealed class LabVolume : IDisposable
{
    private readonly DatasetImage _image;

    private LabVolume(DatasetImage image, Stream volume, NtfsFileSystem fileSystem)
    {
        _image = image;
        Volume = volume;
        FileSystem = fileSystem;
    }

    public Stream Volume { get; }

    public NtfsFileSystem FileSystem { get; }

    public NtfsJournalInfo? Journal => FileSystem.JournalInfo;

    /// <summary>
    /// Opens the NTFS volume of an image read-only (see <see cref="DatasetImage"/> for the disk formats). Hidden, system and metafile entries are shown, 8.3 names are not listed as
    /// entries of their own (the manifests list each file once, by its long name). <paramref name="listedLengths"/> takes lengths from the
    /// directory entries (what a directory listing shows) instead of the data attribute.
    /// </summary>
    public static LabVolume Open(string imagePath, NtfsJournalMode journalMode = NtfsJournalMode.Replay, bool listedLengths = false)
    {
        var image = DatasetImage.Open(imagePath);

        try
        {
            var volume = image.OpenVolume(NtfsFileSystem.Detect, "NTFS");
            var fs = new NtfsFileSystem(volume, journalMode);
            fs.NtfsOptions.HideHiddenFiles = false;
            fs.NtfsOptions.HideSystemFiles = false;
            fs.NtfsOptions.HideMetafiles = true;
            fs.NtfsOptions.HideDosFileNames = true;
            fs.NtfsOptions.FileLengthFromDirectoryEntries = listedLengths;
            return new LabVolume(image, volume, fs);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        FileSystem.Dispose();
        _image.Dispose();
    }
}