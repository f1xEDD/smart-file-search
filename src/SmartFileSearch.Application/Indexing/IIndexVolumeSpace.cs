using System.Security;

namespace SmartFileSearch.Application.Indexing;

/// <summary>Measures the space available to the application on the volume containing its indexes.</summary>
public interface IIndexVolumeSpace
{
    /// <returns>The number of available bytes, or <see langword="null"/> if unknown.</returns>
    long? GetAvailableBytes(string indexesDirectory);
}

internal sealed class DriveIndexVolumeSpace : IIndexVolumeSpace
{
    public long? GetAvailableBytes(string indexesDirectory)
    {
        if (indexesDirectory.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            // On Unix a mounted volume can be nested under another drive root.
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(indexesDirectory)) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            DriveInfo? drive = DriveInfo.GetDrives()
                .Where(candidate => path.StartsWith(candidate.Name.EndsWith(Path.DirectorySeparatorChar)
                    ? candidate.Name
                    : candidate.Name + Path.DirectorySeparatorChar, comparison))
                .MaxBy(candidate => candidate.Name.Length);
            return (drive ?? new DriveInfo(Path.GetPathRoot(path)!)).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }
}
