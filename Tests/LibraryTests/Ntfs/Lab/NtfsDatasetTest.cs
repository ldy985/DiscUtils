using LibraryTests.Dataset;

namespace LibraryTests.Ntfs.Lab;

/// <summary>The NTFS dataset against its list, <c>manifest.json</c> in the dataset folder (see <see cref="DatasetChecks"/>).</summary>
public class NtfsDatasetTest
{
    [NtfsFixtures.FixtureFact]
    public void EveryListedFileHasItsLength() => DatasetChecks.ListedFilesHaveTheirLength(NtfsDataset.Ntfs);
}