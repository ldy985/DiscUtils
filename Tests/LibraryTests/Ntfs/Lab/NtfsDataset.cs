namespace LibraryTests.Ntfs.Lab;

internal sealed class NtfsDataset : Dataset.Dataset
{
    public static readonly NtfsDataset Ntfs = new NtfsDataset("NTFS", "ntfs");
    public NtfsDataset(string prefix, string driver) : base(prefix, driver) { }
}