using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SmartFileSearch.Infrastructure.Storage;

/// <summary>Resolves filesystem aliases without traversing Windows network paths.</summary>
public static class LocalPath
{
    public static string Resolve(string path) => Resolve(Path.GetFullPath(path), 0);

    public static string? TryGetExistingFile(string path)
    {
        try
        {
            string local = Resolve(path);
            return File.Exists(local) ? local : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Resolve(string path, int followedLinks)
    {
        string root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows())
        {
            root = GetLocalWindowsRoot(path, root);
        }

        string current = root;
        foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Combine(current, part);
            // DirectoryInfo can also read a link to a file on Unix. On Windows the link itself is inspected.
            string? target = new DirectoryInfo(next).LinkTarget;
            if (target is null)
            {
                current = next;
                continue;
            }

            if (++followedLinks > 40)
            {
                throw new IOException("The path has too many symbolic links.");
            }

            if (OperatingSystem.IsWindows())
            {
                if (target.StartsWith(@"\??\", StringComparison.Ordinal))
                {
                    target = @"\\?\" + target[4..];
                }
                else if (IsVolumeGuidRoot(Path.GetPathRoot(@"\\?\" + target) ?? ""))
                {
                    // Windows junctions can return a volume GUID without the device prefix.
                    target = @"\\?\" + target;
                }
            }

            current = Resolve(Path.GetFullPath(target, current), followedLinks);
        }

        return current;
    }

    [SupportedOSPlatform("windows")]
    private static string GetLocalWindowsRoot(string path, string root)
    {
        const string globalDevice = @"\\?\GLOBALROOT\Device\";
        string volume = root;
        if (root.Length == 7 && (root.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            root.StartsWith(@"\\.\", StringComparison.Ordinal)) && char.IsAsciiLetter(root[4]) && root[5] == ':')
        {
            volume = root[4..];
        }
        else if (path.StartsWith(globalDevice, StringComparison.OrdinalIgnoreCase))
        {
            int end = path.IndexOf('\\', globalDevice.Length);
            string device = end < 0 ? path[globalDevice.Length..] : path[globalDevice.Length..end];
            // Restrict GLOBALROOT to filesystem volumes. MUP, redirectors and device objects are not files.
            if (IsNumberedDevice(device, "HarddiskVolume") || IsNumberedDevice(device, "HarddiskVolumeShadowCopy") ||
                IsNumberedDevice(device, "CdRom"))
            {
                root = end < 0 ? path : path[..(end + 1)];
                volume = root;
            }
        }

        if ((volume.StartsWith(@"\\", StringComparison.Ordinal) && volume == root &&
             !IsVolumeGuidRoot(volume) && !volume.StartsWith(globalDevice, StringComparison.OrdinalIgnoreCase)) ||
            GetDriveType(Path.EndsInDirectorySeparator(volume) ? volume : volume + "\\") == DriveType.Network)
        {
            throw new IOException("Network paths are unavailable in the local library.");
        }

        return root;
    }

    private static bool IsVolumeGuidRoot(string root) =>
        (root.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
            root.StartsWith(@"\\.\Volume{", StringComparison.OrdinalIgnoreCase)) &&
        Guid.TryParseExact(root.AsSpan(10).TrimEnd('\\'), "B", out _);

    private static bool IsNumberedDevice(string name, string prefix) =>
        name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        name.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0;

    // DllImport keeps the interop declaration in safe C# without enabling unsafe blocks in this project.
    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern DriveType GetDriveType(string rootPathName);
}
